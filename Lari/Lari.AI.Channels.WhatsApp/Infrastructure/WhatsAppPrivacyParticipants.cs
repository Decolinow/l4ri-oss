using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Privacy;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>One number of one business account of a tenant.</summary>
public sealed record WhatsAppSubjectAddress(string TenantId, string ChannelAccountId, string SenderId);

/// <summary>One message text kept by the channel. <c>Direction</c> is <c>inbound</c> or <c>outbound</c>.</summary>
public sealed record WhatsAppStoredMessage(string Direction, DateTimeOffset At, string ChannelAccountId, string SenderId, string Content);

/// <summary>A channel store that holds message text, as retention, export and erasure reach it.</summary>
public interface IWhatsAppContentStore
{
    /// <summary>The messages kept for any of the numbers.</summary>
    Task<IReadOnlyList<WhatsAppStoredMessage>> ListBySubjectAsync(IReadOnlyCollection<WhatsAppSubjectAddress> addresses, CancellationToken cancellationToken);

    /// <summary>Removes them and returns how many stored items changed.</summary>
    Task<int> EraseSubjectAsync(IReadOnlyCollection<WhatsAppSubjectAddress> addresses, CancellationToken cancellationToken);

    /// <summary>Removes everything created before <paramref name="cutoff"/>, whatever its state, and returns how many items.</summary>
    Task<int> PurgeOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken);
}

/// <summary>
/// The WhatsApp data of one user: the number links, the approval prompts and the message text of the linked numbers. The links are removed
/// last, so a repeated erasure still finds the numbers.
/// </summary>
public sealed class WhatsAppPrivacyParticipant(
    IChannelOutboxStore outbox,
    IWhatsAppInboxStore inbox,
    IChannelSenderLinkStore? links = null,
    IChannelApprovalPromptStore? prompts = null) : IDataSubjectParticipant
{
    private const string Channel = "whatsapp";

    /// <inheritdoc />
    public string Area => "whatsapp";

    /// <inheritdoc />
    public async Task<IReadOnlyList<object>> ExportAsync(DataSubjectErasureRequest subject, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var records = new List<object>();
        var own = await LinksAsync(subject, cancellationToken);
        records.AddRange(own);
        if (prompts is IChannelApprovalPromptEraser offered)
        {
            records.AddRange((await offered.ListByApproverAsync(subject.TenantId, subject.UserId, cancellationToken)).Where(p => p.Channel == Channel));
        }

        var addresses = Addresses(own);
        foreach (var store in ContentStores())
        {
            records.AddRange(await store.ListBySubjectAsync(addresses, cancellationToken));
        }

        return records;
    }

    /// <inheritdoc />
    public async Task<int> EraseAsync(DataSubjectErasureRequest subject, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var addresses = Addresses(await LinksAsync(subject, cancellationToken));
        var erased = 0;
        foreach (var store in ContentStores())
        {
            erased += await store.EraseSubjectAsync(addresses, cancellationToken);
        }

        // Prompts and links are removed by user, those of other channels included.
        if (prompts is IChannelApprovalPromptEraser offered)
        {
            erased += await offered.DeleteByApproverAsync(subject.TenantId, subject.UserId, cancellationToken);
        }
        else if (prompts is not null)
        {
            throw new NotSupportedException("The approval prompt store cannot delete the prompts of a user.");
        }

        if (links is IChannelSenderLinkEraser linked)
        {
            erased += await linked.DeleteByUserAsync(subject.TenantId, subject.UserId, cancellationToken);
        }
        else if (links is not null)
        {
            throw new NotSupportedException("The sender link store cannot delete the links of a user.");
        }

        return erased;
    }

    private IEnumerable<IWhatsAppContentStore> ContentStores() => new object[] { outbox, inbox }.OfType<IWhatsAppContentStore>();

    private async Task<IReadOnlyList<ChannelSenderLink>> LinksAsync(DataSubjectErasureRequest subject, CancellationToken cancellationToken)
        => links is null
            ? []
            : (await links.ListAsync(subject.TenantId, cancellationToken))
                .Where(link => link.Channel == Channel && link.UserId == subject.UserId)
                .ToArray();

    private static IReadOnlyCollection<WhatsAppSubjectAddress> Addresses(IEnumerable<ChannelSenderLink> own)
        => own.Select(link => new WhatsAppSubjectAddress(link.TenantId, link.ChannelAccountId, ChannelSenderLink.NormalizeSender(link.SenderId)))
            .ToHashSet();
}

/// <summary>
/// Reads and cuts the messages, statuses and contacts of numbers out of a raw webhook body. The body carries no tenant, so numbers are
/// matched by business account (<c>metadata.phone_number_id</c>) and sender.
/// </summary>
internal static class WhatsAppPayload
{
    private static readonly (string Array, string[] Fields)[] Sections =
    [
        ("messages", ["from", "from_user_id"]),
        ("statuses", ["recipient_id", "recipient_user_id"]),
        ("contacts", ["wa_id", "user_id"])
    ];

    /// <summary>The message objects of the numbers, as raw JSON.</summary>
    public static IEnumerable<WhatsAppStoredMessage> Messages(byte[] payload, DateTimeOffset at, IReadOnlyCollection<WhatsAppSubjectAddress> addresses)
    {
        foreach (var (account, value) in Values(Parse(payload)))
        {
            if (value["messages"] is not JsonArray messages) continue;
            foreach (var message in messages.OfType<JsonObject>())
            {
                if (Match(message, ["from", "from_user_id"], account, addresses) is { } sender)
                {
                    yield return new WhatsAppStoredMessage("inbound", at, account, sender, message.ToJsonString());
                }
            }
        }
    }

    /// <summary>
    /// Removes the numbers from the body. <c>Changed</c> is false when none was there; <c>Remaining</c> is null when nothing of anyone else is left.
    /// </summary>
    public static (bool Changed, byte[]? Remaining) Remove(byte[] payload, IReadOnlyCollection<WhatsAppSubjectAddress> addresses)
    {
        var root = Parse(payload);
        var changed = false;
        var others = false;
        foreach (var (account, value) in Values(root))
        {
            foreach (var (name, fields) in Sections)
            {
                if (value[name] is not JsonArray items) continue;
                for (var index = items.Count - 1; index >= 0; index--)
                {
                    if (items[index] is JsonObject item && Match(item, fields, account, addresses) is not null)
                    {
                        items.RemoveAt(index);
                        changed = true;
                    }
                }

                others |= name != "contacts" && items.Count > 0;
            }
        }

        if (!changed) return (false, payload);
        return (true, others ? JsonSerializer.SerializeToUtf8Bytes(root) : null);
    }

    private static JsonNode? Parse(byte[] payload)
    {
        try
        {
            return JsonNode.Parse(payload);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IEnumerable<(string Account, JsonObject Value)> Values(JsonNode? root)
    {
        if (root is not JsonObject body || body["entry"] is not JsonArray entries) yield break;
        foreach (var entry in entries.OfType<JsonObject>())
        {
            if (entry["changes"] is not JsonArray changes) continue;
            foreach (var change in changes.OfType<JsonObject>())
            {
                if (change["value"] is not JsonObject value) continue;
                yield return (Text((value["metadata"] as JsonObject)?["phone_number_id"]) ?? string.Empty, value);
            }
        }
    }

    private static string? Match(JsonObject item, string[] fields, string account, IReadOnlyCollection<WhatsAppSubjectAddress> addresses)
    {
        foreach (var field in fields)
        {
            if (Text(item[field]) is not { } text) continue;
            var sender = ChannelSenderLink.NormalizeSender(text);
            if (addresses.Any(a => a.ChannelAccountId == account && a.SenderId == sender)) return sender;
        }

        return null;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
