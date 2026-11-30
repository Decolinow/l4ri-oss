using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Email.Domain;

namespace Lari.AI.Channels.Email.Ports;

/// <summary>Official provider API boundary. No SMTP scraping or browser automation is used.</summary>
public interface IEmailProviderClient
{
    /// <summary>Sends one email through the provider.</summary>
    /// <param name="message">The email to send.</param>
    /// <param name="idempotencyKey">Key that is unique per intended email.</param>
    /// <param name="cancellationToken">Token to cancel the send.</param>
    /// <returns>A success result with the provider message id, or a classified failure.</returns>
    Task<OutboundSendResult> SendAsync(
        EmailProviderMessage message,
        string idempotencyKey,
        CancellationToken cancellationToken);
}
