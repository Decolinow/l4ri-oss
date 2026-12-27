using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Core.ChannelSettings;
using Microsoft.Extensions.Options;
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
    private readonly WhatsAppTenantSettingsService? _settings;
    private readonly WhatsAppSpendGuard? _spendGuard;
    private readonly string? _consoleBaseUrl;

    /// <summary>Always the single channel <c>whatsapp</c>.</summary>
    public IReadOnlySet<string> SupportedChannels { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "whatsapp" };

    /// <summary>Creates the sender over the Graph API client.</summary>
    /// <param name="client">The WhatsApp Cloud API client used for every send.</param>
    /// <param name="settings">Saved configuration per tenant; when it holds the sending number, its credentials are used.</param>
    /// <param name="spendGuard">Meters and caps every message not already reserved by the caller.</param>
    /// <param name="options">Says where the console is, for the links of a text.</param>
    public WhatsAppChannelOutboundSender(
        WhatsAppCloudApiClient client,
        WhatsAppTenantSettingsService? settings = null,
        WhatsAppSpendGuard? spendGuard = null,
        IOptions<WhatsAppOptions>? options = null)
    {
        _consoleBaseUrl = options?.Value.ConsoleBaseUrl;
        _client = client;
        _settings = settings;
        _spendGuard = spendGuard;
    }

    /// <summary>Error code of a message held by the spend limits; it was not sent.</summary>
    public const string SpendHoldErrorCode = "whatsapp_spend_hold";

    /// <summary>
    /// Sends one message, choosing the content kind in this order: reply buttons, list, link button, template, first attachment as media, then plain text.
    /// </summary>
    /// <remarks>
    /// Validation problems (no body text, an interactive message over a limit of <see cref="WhatsAppInteractiveLimits"/>, an unsupported media type, a Graph response without a message id) and
    /// <see cref="WhatsAppCloudApiException"/> responses are returned as failed results, not thrown. HTTP 429 and 5xx are marked retryable;
    /// other statuses are terminal. Other exceptions (for example network errors) propagate to the caller.
    /// A message without <see cref="OutboundChannelMessage.SpendReserved"/> is reserved against the monthly spend first
    /// and fails with <see cref="SpendHoldErrorCode"/> when held.
    /// </remarks>
    public async Task<OutboundSendResult> SendAsync(
        OutboundChannelMessage message,
        CancellationToken cancellationToken)
    {
        // Every message leaves through here, also the ones that skip the inbox worker (prompts, notices).
        if (message.Text is { Length: > 0 } text)
        {
            message = message with { Text = WhatsAppLinks.ForPhone(text, _consoleBaseUrl) };
        }

        var account = _settings is null
            ? null
            : await _settings.FindSavedAccountAsync(message.ChannelAccountId, cancellationToken);
        if (_spendGuard is null || message.SpendReserved)
        {
            return await DeliverAsync(message, account, cancellationToken);
        }

        var id = Guid.CreateVersion7();
        var tenantId = message.TenantId ?? account?.TenantId ?? "default";
        if (await _spendGuard.TryReserveDirectAsync(id, tenantId, message, cancellationToken) is { } held)
        {
            return OutboundSendResult.Failure(SpendHoldErrorCode, held);
        }

        // An exception leaves the reservation: the provider may have accepted the message.
        var result = await DeliverAsync(message, account, cancellationToken);
        if (result.IsSuccess)
        {
            await _spendGuard.AcceptedAsync(id, result.ExternalMessageId);
        }
        else
        {
            await _spendGuard.ReleaseAsync(id);
        }

        return result;
    }

    private async Task<OutboundSendResult> DeliverAsync(
        OutboundChannelMessage message,
        WhatsAppAccount? account,
        CancellationToken cancellationToken)
    {
        if (account is not null)
        {
            if (account.Mode == WhatsAppMode.Off || string.IsNullOrEmpty(account.AccessToken))
            {
                return OutboundSendResult.Failure(null, "WhatsApp is off or has no access token for this number.");
            }

            return await new WhatsAppChannelOutboundSender(_client.For(account))
                .DeliverAsync(message, account: null, cancellationToken);
        }

        if (message.InteractiveButtons is { Count: > 0 } buttons)
        {
            return await SendInteractiveAsync(
                WhatsAppInteractiveLimits.CheckButtons(message.Text, buttons),
                () => _client.SendInteractiveAsync(
                    message.ExternalConversationId, message.Text, buttons, message.ReplyToExternalMessageId, cancellationToken));
        }

        if (message.InteractiveList is { } list)
        {
            return await SendInteractiveAsync(
                WhatsAppInteractiveLimits.CheckList(message.Text, list),
                () => _client.SendListAsync(
                    message.ExternalConversationId, message.Text, list, message.ReplyToExternalMessageId, cancellationToken));
        }

        if (message.InteractiveLink is { } link)
        {
            return await SendInteractiveAsync(
                WhatsAppInteractiveLimits.CheckLink(message.Text, link),
                () => _client.SendLinkAsync(
                    message.ExternalConversationId, message.Text, link, message.ReplyToExternalMessageId, cancellationToken));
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

    private static async Task<OutboundSendResult> SendInteractiveAsync(
        string? problem,
        Func<Task<WhatsAppSendResponse>> send)
    {
        if (problem is not null)
        {
            return OutboundSendResult.Failure(null, problem);
        }

        try
        {
            var response = await send();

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
