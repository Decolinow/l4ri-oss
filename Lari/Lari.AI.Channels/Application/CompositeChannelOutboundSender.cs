using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;

namespace Lari.AI.Channels.Application;

/// <summary>
/// Routes each outbound message to the first adapter whose
/// <see cref="IChannelOutboundAdapter.SupportedChannels"/> contains the message
/// channel (trimmed and lower-cased). The adapter list is snapshotted at
/// construction, so the instance is immutable and safe for concurrent use.
/// </summary>
/// <param name="adapters">The enabled channel adapters, evaluated in enumeration order.</param>
public sealed class CompositeChannelOutboundSender(
    IEnumerable<IChannelOutboundAdapter> adapters) : IChannelOutboundSender
{
    private readonly IReadOnlyList<IChannelOutboundAdapter> _adapters = adapters.ToArray();

    /// <summary>
    /// Sends <paramref name="message"/> through the adapter registered for its channel.
    /// </summary>
    /// <param name="message">The message to send; <c>Channel</c> selects the adapter.</param>
    /// <param name="cancellationToken">Token forwarded to the selected adapter.</param>
    /// <returns>
    /// The adapter result, or a non-retryable failure with code
    /// <c>channel_not_configured</c> when no adapter supports the channel.
    /// </returns>
    public Task<OutboundSendResult> SendAsync(
        OutboundChannelMessage message,
        CancellationToken cancellationToken)
    {
        var channel = message.Channel.Trim().ToLowerInvariant();
        var adapter = _adapters.FirstOrDefault(candidate =>
            candidate.SupportedChannels.Contains(channel));
        return adapter is null
            ? Task.FromResult(OutboundSendResult.Failure(
                "channel_not_configured",
                $"No outbound adapter is configured for channel '{channel}'."))
            : adapter.SendAsync(message, cancellationToken);
    }
}
