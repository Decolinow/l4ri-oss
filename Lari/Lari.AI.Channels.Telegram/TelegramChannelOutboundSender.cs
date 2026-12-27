using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Core.Shared.Http;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Telegram;

/// <summary>
/// Sends text and reply buttons with <c>sendMessage</c>, and spoken replies with <c>sendVoice</c>. No other media, templates or
/// channel publication.
/// </summary>
public sealed class TelegramChannelOutboundSender(TelegramBotApiClient client, IOptions<TelegramOptions> options)
    : IChannelOutboundAdapter
{
    /// <summary>Channel name.</summary>
    public const string ChannelName = "telegram";

    /// <summary>Longest text of one Telegram message.</summary>
    public const int MaxMessageCharacters = 4096;

    private const int MaxCallbackDataBytes = 64;
    private const int TimeoutSeconds = 15;
    private const int UploadTimeoutSeconds = 60;
    private const int MaxVoiceBytes = 50 * 1024 * 1024;

    /// <inheritdoc />
    public IReadOnlySet<string> SupportedChannels { get; } = new HashSet<string> { ChannelName };

    /// <inheritdoc />
    public async Task<OutboundSendResult> SendAsync(OutboundChannelMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var settings = options.Value;
        if (!settings.IsOn)
        {
            return OutboundSendResult.Failure("provider_not_configured", "The Telegram channel is off or has no bot token.");
        }

        if (!string.Equals(message.Channel.Trim(), ChannelName, StringComparison.OrdinalIgnoreCase))
        {
            return OutboundSendResult.Failure("unsupported_channel", "This adapter only sends Telegram messages.");
        }

        // Only a private chat (a positive numeric id) is written to, so nothing is ever posted to a group or a channel.
        if (message.ChannelAccountId != settings.BotId
            || !long.TryParse(message.ExternalConversationId, NumberStyles.None, CultureInfo.InvariantCulture, out var chatId))
        {
            return OutboundSendResult.Failure("invalid_recipient", "The recipient is not a private chat of this bot.");
        }

        if (string.IsNullOrWhiteSpace(message.Text))
        {
            return OutboundSendResult.Failure("empty_message", "The message has no text.");
        }

        if (message.Text.Length > MaxMessageCharacters)
        {
            return OutboundSendResult.Failure("message_too_large", "The message is longer than a Telegram message.");
        }

        var buttons = message.InteractiveButtons ?? [];
        if (message.Attachments is { Count: > 0 } || message.TemplateName is not null
            || buttons.Any(button => Encoding.UTF8.GetByteCount(button.Id) > MaxCallbackDataBytes))
        {
            return OutboundSendResult.Failure("unsupported_content", "Telegram messages here carry text and short reply buttons only.");
        }

        var body = new Dictionary<string, object> { ["chat_id"] = chatId, ["text"] = message.Text };
        if (buttons.Count > 0)
        {
            body["reply_markup"] = new
            {
                inline_keyboard = new[] { buttons.Select(button => new { text = button.Title, callback_data = button.Id }).ToArray() }
            };
        }

        if (long.TryParse(message.ReplyToExternalMessageId, NumberStyles.None, CultureInfo.InvariantCulture, out var replyTo))
        {
            body["reply_parameters"] = new { message_id = replyTo, allow_sending_without_reply = true };
        }

        return await DeliverAsync(() => client.CallAsync("sendMessage", body, TimeoutSeconds, cancellationToken));
    }

    /// <summary>Sends an OGG/Opus voice note to a private chat of this bot.</summary>
    /// <param name="externalConversationId">The private chat.</param>
    /// <param name="audio">The OGG/Opus file.</param>
    /// <param name="caption">Text under the voice note; <c>null</c> for none.</param>
    /// <param name="cancellationToken">Stops the upload.</param>
    public async Task<OutboundSendResult> SendVoiceAsync(
        string externalConversationId, ReadOnlyMemory<byte> audio, string? caption, CancellationToken cancellationToken)
    {
        if (!options.Value.IsOn)
        {
            return OutboundSendResult.Failure("provider_not_configured", "The Telegram channel is off or has no bot token.");
        }

        if (!long.TryParse(externalConversationId, NumberStyles.None, CultureInfo.InvariantCulture, out var chatId))
        {
            return OutboundSendResult.Failure("invalid_recipient", "The recipient is not a private chat of this bot.");
        }

        if (audio.IsEmpty)
        {
            return OutboundSendResult.Failure("empty_message", "The voice note has no audio.");
        }

        if (audio.Length > MaxVoiceBytes)
        {
            return OutboundSendResult.Failure("message_too_large", "The voice note is larger than Telegram accepts.");
        }

        using var form = new MultipartFormDataContent
        {
            { new StringContent(chatId.ToString(CultureInfo.InvariantCulture)), "chat_id" }
        };
        var file = new ReadOnlyMemoryContent(audio);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/ogg");
        form.Add(file, "voice", "reply.ogg");
        if (!string.IsNullOrWhiteSpace(caption))
        {
            form.Add(new StringContent(caption), "caption");
        }

        return await DeliverAsync(() => client.PostAsync("sendVoice", form, UploadTimeoutSeconds, cancellationToken));
    }

    private static async Task<OutboundSendResult> DeliverAsync(Func<Task<TelegramResponse>> call)
    {
        try
        {
            var response = await call();
            if (response.Ok && response.Result.ValueKind == JsonValueKind.Object
                && response.Result.TryGetProperty("message_id", out var id) && id.TryGetInt64(out var messageId))
            {
                return OutboundSendResult.Success(messageId.ToString(CultureInfo.InvariantCulture));
            }

            return OutboundSendResult.Failure(
                response.StatusCode.ToString(CultureInfo.InvariantCulture), response.Description, response.StatusCode == 429);
        }
        catch (HttpRequestException exception) when (OutboundHttp.IsDefinitelyNotSent(exception))
        {
            return OutboundSendResult.Failure("transport_error", "Telegram could not be reached.", retryable: true);
        }
        catch (HttpRequestException)
        {
            return OutboundSendResult.Failure("telegram_outcome_unknown", "The message may or may not have been sent.");
        }
    }
}
