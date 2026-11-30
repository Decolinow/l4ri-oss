using Lari.AI.Channels.Domain;

namespace Lari.AI.Channels.Ports;

/// <summary>
/// Sends one outbound message over a channel transport. Implementations are
/// transport adapters (e.g. the WhatsApp Graph API client).
/// </summary>
public interface IChannelOutboundSender
{
    /// <summary>Attempts to send one message.</summary>
    /// <param name="message">The message to deliver.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>A result describing success (with the provider message id) or failure and whether it is retryable.</returns>
    Task<OutboundSendResult> SendAsync(
        OutboundChannelMessage message,
        CancellationToken cancellationToken);
}
