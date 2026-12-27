using System.Globalization;
using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Core.Voice.Domain;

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
    /// Items missing required ids, and status values other than sent/delivered/read/played/failed, are skipped.
    /// A message without <c>from</c> is kept when it carries a business-scoped user id (<c>from_user_id</c>). Throws <see cref="JsonException"/> when the payload is not valid JSON.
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
                var senderUserIds = ReadSenderUserIds(value);

                if (value.TryGetProperty("messages", out var messages))
                {
                    foreach (var message in messages.EnumerateArray())
                    {
                        var inbound = NormalizeMessage(
                            channelAccountId,
                            senderNames,
                            senderUserIds,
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
        IReadOnlyDictionary<string, string> senderUserIds,
        JsonElement message)
    {
        var externalMessageId = ReadString(message, "id");
        var from = NullIfEmpty(ReadString(message, "from"));
        var userId = NullIfEmpty(ReadString(message, "from_user_id"));
        if (userId is null && from is not null && senderUserIds.TryGetValue(from, out var contactUserId))
        {
            userId = contactUserId;
        }

        var sender = from ?? userId;
        if (externalMessageId is null || sender is null)
        {
            return null;
        }

        var type = MapMessageType(ReadString(message, "type"));

        return new InboundChannelMessage(
            TenantId: string.Empty, // resolved from phone_number_id by the conversation resolver
            Channel: ChannelName,
            ChannelAccountId: channelAccountId,
            ExternalConversationId: sender,
            ExternalMessageId: externalMessageId,
            SenderId: sender,
            SenderName: senderNames.TryGetValue(sender, out var name) ? name : null,
            Type: type,
            Text: ReadMessageText(message, type),
            OccurredAt: ReadUnixTimestamp(message),
            ReplyToExternalMessageId: ReadString(message, "context", "id"),
            Attachments: ReadAttachments(message, type),
            Metadata: JsonDocument.Parse(message.GetRawText()),
            ReplyId: ReadReplyId(message, type),
            SenderUserId: userId)
        {
            InputOrigin = type == ChannelMessageType.Audio ? InputOrigin.ChannelVoiceNote : InputOrigin.Typed
        };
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

        var errors = ReadStatusErrors(status);
        return new ChannelStatusUpdate(
            externalMessageId,
            mapped.Value,
            ReadUnixTimestamp(status),
            ErrorDescription: errors is null ? null : errors[0].Message ?? errors[0].Title,
            Errors: errors,
            PricingModel: ReadString(status, "pricing", "pricing_model"),
            PricingCategory: ReadString(status, "pricing", "category"),
            Billable: ReadBillable(status));
    }

    // "billable" is being retired by Meta in favour of "type", where only "regular" is charged.
    private static bool? ReadBillable(JsonElement status)
        => bool.TryParse(ReadString(status, "pricing", "billable"), out var billable)
            ? billable
            : ReadString(status, "pricing", "type") is { } type ? type == "regular" : null;

    private static IReadOnlyList<ChannelStatusError>? ReadStatusErrors(JsonElement status)
    {
        if (!status.TryGetProperty("errors", out var errors) ||
            errors.ValueKind != JsonValueKind.Array ||
            errors.GetArrayLength() == 0)
        {
            return null;
        }

        return errors.EnumerateArray()
            .Select(error => new ChannelStatusError(
                int.TryParse(ReadString(error, "code"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) ? code : null,
                ReadString(error, "title"),
                ReadString(error, "message"),
                ReadString(error, "error_data", "details")))
            .ToList();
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
            var name = ReadString(contact, "profile", "name");
            if (name is null)
            {
                continue;
            }

            if (ReadString(contact, "wa_id") is { } waId)
            {
                names[waId] = name;
            }

            if (ReadString(contact, "user_id") is { } userId)
            {
                names[userId] = name;
            }
        }

        return names;
    }

    private static IReadOnlyDictionary<string, string> ReadSenderUserIds(JsonElement value)
    {
        var userIds = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!value.TryGetProperty("contacts", out var contacts))
        {
            return userIds;
        }

        foreach (var contact in contacts.EnumerateArray())
        {
            if (ReadString(contact, "wa_id") is { } waId && NullIfEmpty(ReadString(contact, "user_id")) is { } userId)
            {
                userIds[waId] = userId;
            }
        }

        return userIds;
    }

    private static IReadOnlyCollection<ChannelAttachment> ReadAttachments(
        JsonElement message,
        ChannelMessageType type)
    {
        // Only the object named after a media type is media: a quoted-message "context" also has an "id".
        if (type is not (ChannelMessageType.Audio
            or ChannelMessageType.Image
            or ChannelMessageType.Document
            or ChannelMessageType.Video
            or ChannelMessageType.Sticker)
            || !message.TryGetProperty(type.ToString().ToLowerInvariant(), out var media)
            || ReadString(media, "id") is not { } mediaId)
        {
            return [];
        }

        var mimeType = ReadString(media, "mime_type") ?? "application/octet-stream";
        return [new ChannelAttachment(mediaId, type, mimeType, ReadString(media, "filename"))];
    }

    private static string? ReadMessageText(JsonElement message, ChannelMessageType type)
        => type switch
        {
            ChannelMessageType.Text => ReadString(message, "text", "body"),
            ChannelMessageType.Button => ReadString(message, "button", "text"),
            ChannelMessageType.Interactive => ReadString(message, "interactive", "button_reply", "title")
                ?? ReadString(message, "interactive", "list_reply", "title"),
            // The caption written with a picture, a file or a video is what the person said.
            ChannelMessageType.Image => ReadString(message, "image", "caption"),
            ChannelMessageType.Document => ReadString(message, "document", "caption"),
            ChannelMessageType.Video => ReadString(message, "video", "caption"),
            _ => null,
        };

    private static string? ReadReplyId(JsonElement message, ChannelMessageType type)
        => type switch
        {
            ChannelMessageType.Button => ReadString(message, "button", "payload"),
            ChannelMessageType.Interactive => ReadString(message, "interactive", "button_reply", "id")
                ?? ReadString(message, "interactive", "list_reply", "id"),
            _ => null,
        };

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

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
            "played" => ChannelMessageStatus.Played,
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
