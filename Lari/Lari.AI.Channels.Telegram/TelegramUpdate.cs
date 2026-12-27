using System.Globalization;
using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Channels.Telegram;

/// <summary>
/// One update of the Bot API that this channel serves: a text message, a voice note or audio file, or a button tap of a person
/// in their private chat with the bot. Groups, channels, other bots, edits and other media are not read.
/// </summary>
public sealed record TelegramUpdate(long UpdateId, InboundChannelMessage Message, string? CallbackQueryId)
{
    /// <summary>The audio still to be downloaded and transcribed; <c>null</c> for a message without audio.</summary>
    public TelegramAudio? Audio { get; init; }

    /// <summary>Reads an update, or returns null when it is not one this channel serves.</summary>
    /// <param name="update">The update, from a transport that verified it came from Telegram.</param>
    /// <param name="tenantId">Tenant of the bot; never read from the update.</param>
    /// <param name="botId">The receiving bot.</param>
    /// <param name="now">Time of a button tap, which Telegram does not date.</param>
    public static TelegramUpdate? Read(JsonElement update, string tenantId, string botId, DateTimeOffset now)
    {
        if (Number(update, "update_id") is not { } updateId)
        {
            return null;
        }

        if (Child(update, "callback_query") is { } callback)
        {
            if (Child(callback, "message") is not { } tappedOn || Sender(callback, tappedOn) is not { } tapped
                || Text(callback, "id") is not { } callbackId || Text(callback, "data") is not { } data)
            {
                return null;
            }

            var metadata = JsonSerializer.SerializeToDocument(new { interactive = new { button_reply = new { id = data } } });
            return new TelegramUpdate(
                updateId,
                Inbound($"callback:{callbackId}", tapped, ChannelMessageType.Interactive, null, now,
                    Number(tappedOn, "message_id"), metadata),
                callbackId);
        }

        if (Child(update, "message") is not { } message
            || Sender(message, message) is not { } sender
            || Number(message, "message_id") is not { } messageId
            || Number(message, "date") is not { } date)
        {
            return null;
        }

        var audio = ReadAudio(message);
        var text = Text(message, audio is null ? "text" : "caption");
        if (audio is null && text is null)
        {
            return null;
        }

        var quoted = Child(message, "reply_to_message") is { } reply ? Number(reply, "message_id") : null;
        var inbound = Inbound(
            messageId.ToString(CultureInfo.InvariantCulture), sender,
            audio is null ? ChannelMessageType.Text : ChannelMessageType.Audio, text,
            DateTimeOffset.FromUnixTimeSeconds(date), quoted, JsonDocument.Parse("{}"));
        return new TelegramUpdate(
            updateId, audio is null ? inbound : inbound with { InputOrigin = InputOrigin.ChannelVoiceNote }, null)
        {
            Audio = audio
        };

        InboundChannelMessage Inbound(
            string id, (string Id, string? Name) from, ChannelMessageType type, string? body, DateTimeOffset at, long? replyTo,
            JsonDocument metadata)
            => new(tenantId, TelegramChannelOutboundSender.ChannelName, botId, from.Id, id, from.Id, from.Name, type, body, at,
                replyTo?.ToString(CultureInfo.InvariantCulture), [], metadata);
    }

    private static TelegramAudio? ReadAudio(JsonElement message)
    {
        var note = Child(message, "voice");
        if ((note ?? Child(message, "audio")) is not { } audio || Text(audio, "file_id") is not { Length: > 0 } fileId)
        {
            return null;
        }

        return new TelegramAudio(
            fileId,
            Text(audio, "mime_type") ?? (note is null ? "audio/mpeg" : "audio/ogg"),
            Number(audio, "duration"),
            Number(audio, "file_size"),
            Text(audio, "file_name"));
    }

    // The person who wrote or tapped, only in their own private chat.
    private static (string Id, string? Name)? Sender(JsonElement holder, JsonElement message)
    {
        if (Child(holder, "from") is not { } from
            || (from.TryGetProperty("is_bot", out var bot) && bot.ValueKind != JsonValueKind.False)
            || Number(from, "id") is not { } id || id <= 0
            || Child(message, "chat") is not { } chat
            || Text(chat, "type") != "private"
            || Number(chat, "id") != id)
        {
            return null;
        }

        return (id.ToString(CultureInfo.InvariantCulture), Text(from, "first_name"));
    }

    private static JsonElement? Child(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var child)
            && child.ValueKind == JsonValueKind.Object ? child : null;

    private static long? Number(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
