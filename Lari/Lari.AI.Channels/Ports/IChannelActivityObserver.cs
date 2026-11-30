using Lari.AI.Channels.Domain;

namespace Lari.AI.Channels.Ports;

/// <summary>
/// Optional sink for normalized inbound and accepted outbound channel
/// activity. Implementations must be idempotent by channel/account/message.
/// </summary>
public interface IChannelActivityObserver
{
    /// <summary>Records one normalized inbound or accepted outbound activity.</summary>
    /// <param name="observation">The channel-neutral activity.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    Task ObserveAsync(
        ChannelActivityObservation observation,
        CancellationToken cancellationToken);
}
