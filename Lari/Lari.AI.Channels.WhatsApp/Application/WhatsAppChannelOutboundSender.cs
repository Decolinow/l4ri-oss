using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.WhatsApp.Infrastructure;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>
/// Bridges the channel outbound port to the WhatsApp Graph API client.
/// Agent results never call the Graph API directly — this sender is invoked
/// by the outbox delivery worker, and failures are returned as
/// <see cref="OutboundSendResult"/> for retry policy decisions. Supports
/// text messages and media (the first attachment, sent by media id with an
/// optional caption for image/document/video).
/// </summary>
public sealed class WhatsAppChannelOutboundSender : IChannelOutboundAdapter
{
    private readonly WhatsAppCloudApiClient _client;

    /// <summary>Always the single channel <c>whatsapp</c>.</summary>
    public IReadOnlySet<string> SupportedChannels { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "whatsapp" };

    /// <summary>Creates the sender over the Graph API client.</summary>
    /// <param name="client">The WhatsApp Cloud API client used for every send.</param>
    public WhatsAppChannelOutboundSender(WhatsAppCloudApiClient client)
    {
        _client = client;
    }

    /// <summary>
    /// Sends one message, choosing the content kind in this order: interactive buttons, template, first attachment as media, then plain text.
    /// </summary>
    /// <remarks>
    /// Validation problems (no body text, a button count outside 1 to 3, an unsupported media type, a Graph response without a message id) and
    /// <see cref="WhatsAppCloudApiException"/> responses are returned as failed results, not thrown. HTTP 429 and 5xx are marked retryable;
    /// other statuses are terminal. Other exceptions (for example network errors) propagate to the caller.
    /// </remarks>
    public async Task<OutboundSendResult> SendAsync(
        OutboundChannelMessage message,
        CancellationToken cancellationToken)
    {
        if (message.InteractiveButtons is { Count: > 0 } buttons)
        {
            return await SendInteractiveAsync(
                message,
                buttons,
                cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(message.TemplateName))
        {
            return await SendTemplateAsync(message, cancellationToken);
        }

        if (message.Attachments is { Count: > 0 } attachments)
        {
            return await SendMediaAsync(
                message,
                attachments.First(),
                cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(message.Text))
        {
            return OutboundSendResult.Failure(
                null,
                "Only text messages are supported when there is no attachment, template, or interactive buttons.");
        }

        try
        {
            var response = await _client.SendTextAsync(
                message.ExternalConversationId,
                message.Text,
                message.ReplyToExternalMessageId,
                cancellationToken);

            var externalId = response.Messages?.FirstOrDefault()?.Id;
            return externalId is null
                ? OutboundSendResult.Failure(null, "WhatsApp API response contained no message id.")
                : OutboundSendResult.Success(externalId);
        }
        catch (WhatsAppCloudApiException exception)
        {
            return ToFailure(exception);
        }
    }

    private async Task<OutboundSendResult> SendInteractiveAsync(
        OutboundChannelMessage message,
        IReadOnlyCollection<ChannelInteractiveButton> buttons,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message.Text))
        {
            return OutboundSendResult.Failure(
                null,
                "Interactive messages require body text.");
        }

        if (buttons.Count is < 1 or > 3)
        {
            return OutboundSendResult.Failure(
                null,
                "Interactive messages require 1 to 3 buttons.");
        }

        try
        {
            var response = await _client.SendInteractiveAsync(
                message.ExternalConversationId,
                message.Text,
                buttons,
                message.ReplyToExternalMessageId,
                cancellationToken);

            var externalId = response.Messages?.FirstOrDefault()?.Id;
            return externalId is null
                ? OutboundSendResult.Failure(null, "WhatsApp API response contained no message id.")
                : OutboundSendResult.Success(externalId);
        }
        catch (WhatsAppCloudApiException exception)
        {
            return ToFailure(exception);
        }
    }

    private async Task<OutboundSendResult> SendTemplateAsync(
        OutboundChannelMessage message,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.SendTemplateAsync(
                message.ExternalConversationId,
                message.TemplateName!,
                message.TemplateLanguage,
                message.TemplateBodyParameters,
                message.TemplateHeaderParameters,
                message.ReplyToExternalMessageId,
                cancellationToken);

            var externalId = response.Messages?.FirstOrDefault()?.Id;
            return externalId is null
                ? OutboundSendResult.Failure(null, "WhatsApp API response contained no message id.")
                : OutboundSendResult.Success(externalId);
        }
        catch (WhatsAppCloudApiException exception)
        {
            return ToFailure(exception);
        }
    }

    private async Task<OutboundSendResult> SendMediaAsync(
        OutboundChannelMessage message,
        ChannelAttachment attachment,
        CancellationToken cancellationToken)
    {
        if (!WhatsAppCloudApiClient.TryGetMediaType(attachment.Type, out _))
        {
            return OutboundSendResult.Failure(
                null,
                $"Media type '{attachment.Type}' is not supported by this MVP sender.");
        }

        // The MVP sends the first attachment only; its text becomes the media
        // caption for types that support it (image/document/video).
        var caption = attachment.Type is ChannelMessageType.Image
            or ChannelMessageType.Document
            or ChannelMessageType.Video
                ? message.Text
                : null;

        try
        {
            var response = await _client.SendMediaAsync(
                message.ExternalConversationId,
                attachment.Id,
                attachment.Type,
                caption,
                message.ReplyToExternalMessageId,
                cancellationToken);

            var externalId = response.Messages?.FirstOrDefault()?.Id;
            return externalId is null
                ? OutboundSendResult.Failure(null, "WhatsApp API response contained no message id.")
                : OutboundSendResult.Success(externalId);
        }
        catch (WhatsAppCloudApiException exception)
        {
            return ToFailure(exception);
        }
    }

    /// <summary>
    /// Maps a non-success Graph API response to a send failure. HTTP 429 (rate
    /// limited) and 5xx responses are transient and retryable; every other
    /// status (for example a 4xx rejection of the recipient or payload) is terminal.
    /// </summary>
    private static OutboundSendResult ToFailure(WhatsAppCloudApiException exception)
    {
        var statusCode = (int)exception.StatusCode;
        var retryable = statusCode == 429 || statusCode >= 500;
        return OutboundSendResult.Failure(statusCode.ToString(), exception.ResponseBody, retryable);
    }
}
