using Lari.AI.Channels.Domain;

namespace Lari.AI.Channels.WhatsApp.Domain;

/// <summary>
/// Idempotency keys for normalized WhatsApp events. The
/// webhook inbox deduplicates byte-identical payloads; these keys deduplicate
/// at the event level after normalization.
/// </summary>
public static class WhatsAppEventKey
{
    /// <summary>Builds the idempotency key of a normalized event.</summary>
    /// <param name="channelEvent">The event. A message yields <c>whatsapp:inbound:&lt;account&gt;:&lt;message id&gt;</c>; a status update yields <c>whatsapp:status:&lt;account&gt;:&lt;message id&gt;:&lt;status&gt;:&lt;unix seconds&gt;</c>.</param>
    /// <returns>The key.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="channelEvent"/> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">The event is neither a message nor a status update.</exception>
    public static string For(InboundChannelEvent channelEvent)
    {
        ArgumentNullException.ThrowIfNull(channelEvent);

        if (channelEvent.IsMessage)
        {
            return $"whatsapp:inbound:{channelEvent.ChannelAccountId}:{channelEvent.Message!.ExternalMessageId}";
        }

        if (channelEvent.IsStatusUpdate)
        {
            var update = channelEvent.StatusUpdate!;
            return $"whatsapp:status:{channelEvent.ChannelAccountId}:{update.ExternalMessageId}:{update.Status}:{update.OccurredAt.ToUnixTimeSeconds()}";
        }

        throw new ArgumentException(
            "Event is neither a message nor a status update.",
            nameof(channelEvent));
    }
}
