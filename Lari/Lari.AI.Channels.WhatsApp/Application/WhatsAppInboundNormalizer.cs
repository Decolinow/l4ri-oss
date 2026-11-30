using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>
/// Turns a raw WhatsApp Cloud API webhook payload into normalized
/// <see cref="InboundChannelEvent"/>s. The envelope is parsed resiliently
/// (only the outer shape is strongly typed); each message/status object is
/// read from its <see cref="JsonElement"/> so unknown or future message
/// types never break the whole payload. Tenant resolution is deliberately
/// absent here — it comes from <c>phone_number_id</c> via the conversation
/// resolver, never from a sender-supplied value.
/// </summary>
public sealed class WhatsAppInboundNormalizer : IChannelInboundNormalizer
{
    /// <summary>Channel name stamped on every normalized event (<c>whatsapp</c>).</summary>
    public const string ChannelName = "whatsapp";

    /// <inheritdoc/>
    /// <remarks>
    /// Reads <c>entry[].changes[].value</c>; <c>messages</c> become inbound messages (with an empty tenant id, to be resolved later) and <c>statuses</c> become status updates.
    /// Items missing required ids, and status values other than sent/delivered/read/failed, are skipped. Throws <see cref="JsonException"/> when the payload is not valid JSON.
    /// </remarks>
    public ValueTask<IReadOnlyCollection<InboundChannelEvent>> NormalizeAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        var events = new List<InboundChannelEvent>();

        if (!root.TryGetProperty("entry", out var entries))
        {
            return new ValueTask<IReadOnlyCollection<InboundChannelEvent>>(events);
        }

        foreach (var entry in entries.EnumerateArray())
        {
            if (!entry.TryGetProperty("changes", out var changes))
            {
                continue;
            }

            foreach (var change in changes.EnumerateArray())
            {
                if (!change.TryGetProperty("value", out var value))
                {
                    continue;
                }

                var channelAccountId = ReadString(value, "metadata", "phone_number_id")
                    ?? string.Empty;
                var senderNames = ReadSenderNames(value);

                if (value.TryGetProperty("messages", out var messages))
                {
                    foreach (var message in messages.EnumerateArray())
                    {
                        var inbound = NormalizeMessage(
                            channelAccountId,
                            senderNames,
                            message);
                        if (inbound is not null)
                        {
                            events.Add(new InboundChannelEvent(
                                ChannelName,
                                channelAccountId,
                                inbound.OccurredAt,
                                Message: inbound));
                        }
                    }
                }

                if (value.TryGetProperty("statuses", out var statuses))
                {
                    foreach (var status in statuses.EnumerateArray())
                    {
                        var update = NormalizeStatus(status);
                        if (update is not null)
                        {
                            events.Add(new InboundChannelEvent(
                                ChannelName,
                                channelAccountId,
                                update.OccurredAt,
                                StatusUpdate: update));
                        }
                    }
                }
            }
        }

        return new ValueTask<IReadOnlyCollection<InboundChannelEvent>>(events);
    }

    private static InboundChannelMessage? NormalizeMessage(
        string channelAccountId,
        IReadOnlyDictionary<string, string> senderNames,
        JsonElement message)
    {
        var externalMessageId = ReadString(message, "id");
        var from = ReadString(message, "from");

        if (externalMessageId is null || from is null)
        {
            return null;
        }

        var type = MapMessageType(ReadString(message, "type"));

        return new InboundChannelMessage(
            TenantId: string.Empty, // resolved from phone_number_id by the conversation resolver
            Channel: ChannelName,
            ChannelAccountId: channelAccountId,
            ExternalConversationId: from,
            ExternalMessageId: externalMessageId,
            SenderId: from,
            SenderName: senderNames.TryGetValue(from, out var name) ? name : null,
            Type: type,
            Text: ReadMessageText(message, type),
            OccurredAt: ReadUnixTimestamp(message),
            ReplyToExternalMessageId: ReadString(message, "context", "id"),
            Attachments: ReadAttachments(message, type),
            Metadata: JsonDocument.Parse(message.GetRawText()));
    }

    private static ChannelStatusUpdate? NormalizeStatus(JsonElement status)
    {
        var externalMessageId = ReadString(status, "id");
        var statusValue = ReadString(status, "status");
        var mapped = MapMessageStatus(statusValue);
        if (externalMessageId is null || mapped is null)
        {
            return null;
        }

        return new ChannelStatusUpdate(
            externalMessageId,
            mapped.Value,
            ReadUnixTimestamp(status),
            ErrorDescription: ReadStatusError(status));
    }

    private static string? ReadStatusError(JsonElement status)
    {
        if (!status.TryGetProperty("errors", out var errors) ||
            errors.ValueKind != JsonValueKind.Array ||
            !errors.EnumerateArray().Any())
        {
            return null;
        }

        var first = errors.EnumerateArray().First();
        return ReadString(first, "message") ?? ReadString(first, "title");
    }

    private static IReadOnlyDictionary<string, string> ReadSenderNames(JsonElement value)
    {
        if (!value.TryGetProperty("contacts", out var contacts))
        {
            return new Dictionary<string, string>();
        }

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var contact in contacts.EnumerateArray())
        {
            var waId = ReadString(contact, "wa_id");
            var name = ReadString(contact, "profile", "name");
            if (waId is not null && name is not null)
            {
                names[waId] = name;
            }
        }

        return names;
    }

    private static IReadOnlyCollection<ChannelAttachment> ReadAttachments(
        JsonElement message,
        ChannelMessageType type)
    {
        if (type is ChannelMessageType.Text
            or ChannelMessageType.Location
            or ChannelMessageType.Contacts
            or ChannelMessageType.Reaction
            or ChannelMessageType.Unknown)
        {
            return [];
        }

        var attachments = new List<ChannelAttachment>();
        foreach (var property in message.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var mediaId = ReadString(property.Value, "id");
            if (mediaId is null)
            {
                continue;
            }

            attachments.Add(new ChannelAttachment(
                mediaId,
                type,
                ReadString(property.Value, "mime_type") ?? "application/octet-stream"));
        }

        return attachments;
    }

    private static string? ReadMessageText(JsonElement message, ChannelMessageType type)
        => type switch
        {
            ChannelMessageType.Text => ReadString(message, "text", "body"),
            ChannelMessageType.Button => ReadString(message, "button", "text"),
            _ => null,
        };

    private static ChannelMessageType MapMessageType(string? raw)
        => raw?.ToLowerInvariant() switch
        {
            "text" => ChannelMessageType.Text,
            "audio" => ChannelMessageType.Audio,
            "image" => ChannelMessageType.Image,
            "document" => ChannelMessageType.Document,
            "video" => ChannelMessageType.Video,
            "sticker" => ChannelMessageType.Sticker,
            "location" => ChannelMessageType.Location,
            "contacts" => ChannelMessageType.Contacts,
            "interactive" => ChannelMessageType.Interactive,
            "reaction" => ChannelMessageType.Reaction,
            "button" => ChannelMessageType.Button,
            _ => ChannelMessageType.Unknown,
        };

    private static ChannelMessageStatus? MapMessageStatus(string? raw)
        => raw?.ToLowerInvariant() switch
        {
            "sent" => ChannelMessageStatus.Sent,
            "delivered" => ChannelMessageStatus.Delivered,
            "read" => ChannelMessageStatus.Read,
            "failed" => ChannelMessageStatus.Failed,
            _ => null,
        };

    private static DateTimeOffset ReadUnixTimestamp(JsonElement element)
    {
        var raw = ReadString(element, "timestamp");
        if (long.TryParse(raw, out var unixSeconds))
        {
            return DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        }

        return DateTimeOffset.UtcNow;
    }

    private static string? ReadString(JsonElement element, params string[] path)
    {
        JsonElement current = element;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object ||
                !current.TryGetProperty(segment, out current))
            {
                return null;
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.Null => null,
            _ => current.ToString(),
        };
    }
}
