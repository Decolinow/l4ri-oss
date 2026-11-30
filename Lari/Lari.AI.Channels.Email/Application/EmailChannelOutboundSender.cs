using System.Net.Mail;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Email.Configuration;
using Lari.AI.Channels.Email.Domain;
using Lari.AI.Channels.Email.Ports;
using Lari.AI.Channels.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.Email.Application;

/// <summary>
/// Outbound adapter for the <c>email</c> channel. It validates the message and builds a plain-text <see cref="EmailProviderMessage"/> with the configured sender and subject, then hands it to the provider client.
/// Replies are always single-recipient text emails: the recipient is <c>ExternalConversationId</c>, and the subject is always <see cref="EmailOptions.DefaultSubject"/>.
/// </summary>
/// <param name="provider">The provider client that performs the send.</param>
/// <param name="options">Source of the sender identity, default subject and message size limit.</param>
public sealed class EmailChannelOutboundSender(
    IEmailProviderClient provider,
    IOptions<EmailOptions> options) : IChannelOutboundAdapter
{
    private readonly IEmailProviderClient _provider = provider;
    private readonly EmailOptions _options = options.Value;

    /// <summary>The failure code of a send that carries no usable idempotency key (the code every publishing adapter uses).</summary>
    public const string MissingIdempotencyKeyCode = "missing_idempotency_key";

    /// <summary>The single channel <c>email</c> (case-insensitive).</summary>
    public IReadOnlySet<string> SupportedChannels { get; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "email" };

    /// <summary>Validates and sends one email.</summary>
    /// <remarks>
    /// Returns non-retryable failures, in this order: <c>unsupported_channel</c>, <c>invalid_recipient</c> (<c>ExternalConversationId</c> is not a valid address), <c>empty_message</c>, <c>message_too_large</c>
    /// (longer than <see cref="EmailOptions.MaxMessageCharacters"/>) and <c>missing_idempotency_key</c>. Anything else is the provider client's result.
    /// </remarks>
    /// <param name="message">The message; <c>Text</c> becomes the body and <c>IdempotencyKey</c> is required.</param>
    /// <param name="cancellationToken">Token forwarded to the provider client.</param>
    /// <returns>The provider result, or one of the failures above.</returns>
    public Task<OutboundSendResult> SendAsync(
        OutboundChannelMessage message,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(message.Channel, "email", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(OutboundSendResult.Failure(
                "unsupported_channel",
                "The email adapter only handles the email channel."));
        }

        if (!MailAddress.TryCreate(message.ExternalConversationId, out var recipient))
        {
            return Task.FromResult(OutboundSendResult.Failure(
                "invalid_recipient",
                "The email recipient is not a valid address."));
        }

        if (string.IsNullOrWhiteSpace(message.Text))
        {
            return Task.FromResult(OutboundSendResult.Failure(
                "empty_message",
                "An email message must contain text."));
        }

        if (message.Text.Length > _options.MaxMessageCharacters)
        {
            return Task.FromResult(OutboundSendResult.Failure(
                "message_too_large",
                $"An email message cannot exceed {_options.MaxMessageCharacters} characters."));
        }

        if (string.IsNullOrWhiteSpace(message.IdempotencyKey))
        {
            return Task.FromResult(OutboundSendResult.Failure(
                MissingIdempotencyKeyCode,
                "An idempotency key is required and must be unique per intended post.",
                retryable: false));
        }

        return _provider.SendAsync(
            new EmailProviderMessage(
                _options.FromAddress,
                _options.FromName,
                recipient.Address,
                _options.DefaultSubject,
                message.Text),
            message.IdempotencyKey,
            cancellationToken);
    }
}
