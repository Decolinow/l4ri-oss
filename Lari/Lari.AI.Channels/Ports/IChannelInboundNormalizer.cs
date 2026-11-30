using Lari.AI.Channels.Domain;

namespace Lari.AI.Channels.Ports;

/// <summary>
/// Turns a raw webhook payload (transport envelope) into normalized
/// <see cref="InboundChannelEvent"/>s. Transport-specific parsing lives here;
/// everything downstream is channel-agnostic.
/// </summary>
public interface IChannelInboundNormalizer
{
    /// <summary>Normalizes one raw webhook payload.</summary>
    /// <param name="payload">The raw request body bytes, exactly as received.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The messages and status updates found in the payload; empty when it holds none.</returns>
    ValueTask<IReadOnlyCollection<InboundChannelEvent>> NormalizeAsync(
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken);
}
