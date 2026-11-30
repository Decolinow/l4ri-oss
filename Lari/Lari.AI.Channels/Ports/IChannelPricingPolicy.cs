using Lari.AI.Channels.Domain;

namespace Lari.AI.Channels.Ports;

/// <summary>
/// Applies transport-aware billing rules (per-message pricing categories,
/// template vs free-form, currency) before an outbound message is sent.
/// Rules are kept out of adapters because they change over time.
/// </summary>
public interface IChannelPricingPolicy
{
    /// <summary>Evaluates the pricing category and cost of sending a message.</summary>
    /// <param name="message">The message about to be sent.</param>
    /// <param name="conversation">The conversation it belongs to.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The pricing decision.</returns>
    ValueTask<MessagePricingDecision> EvaluateAsync(
        OutboundChannelMessage message,
        ChannelConversation conversation,
        CancellationToken cancellationToken);
}
