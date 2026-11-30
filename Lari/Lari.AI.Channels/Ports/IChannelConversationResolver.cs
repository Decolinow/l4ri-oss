using Lari.AI.Channels.Domain;

namespace Lari.AI.Channels.Ports;

/// <summary>
/// Resolves the <see cref="ChannelConversation"/> (and its bound LARI agent
/// session) for an inbound message — creating it when the conversation is
/// new. Tenant resolution must come from transport-scoped identity, never
/// from a value supplied by the sender.
/// </summary>
public interface IChannelConversationResolver
{
    /// <summary>Finds or creates the conversation for an inbound message.</summary>
    /// <param name="message">The normalized inbound message.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The existing or newly created conversation.</returns>
    Task<ChannelConversation> ResolveAsync(
        InboundChannelMessage message,
        CancellationToken cancellationToken);
}
