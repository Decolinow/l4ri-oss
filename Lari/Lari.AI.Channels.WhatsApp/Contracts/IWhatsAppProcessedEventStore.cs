namespace Lari.AI.Channels.WhatsApp.Contracts;

/// <summary>
/// Idempotency store for normalized inbound events. The webhook inbox only
/// deduplicates byte-identical payloads; this store deduplicates at the event
/// level using the keys
/// (<c>whatsapp:inbound:&lt;phone_number_id&gt;:&lt;message_id&gt;</c> and
/// <c>whatsapp:status:&lt;phone_number_id&gt;:&lt;wamid&gt;:&lt;status&gt;:&lt;unix seconds&gt;</c>), built by
/// <see cref="Lari.AI.Channels.WhatsApp.Domain.WhatsAppEventKey.For"/>.
/// </summary>
public interface IWhatsAppProcessedEventStore
{
    /// <summary>
    /// Marks an event key as processed. Returns <c>false</c> when the key was
    /// already seen — the event is a duplicate and must be skipped.
    /// </summary>
    Task<bool> TryMarkAsync(
        string eventKey,
        CancellationToken cancellationToken);

    /// <summary>
    /// Non-marking peek: returns <c>true</c> when the event key was already
    /// committed. Used by the worker to deduplicate message events before
    /// their deferred commit (a failed agent run leaves the events unmarked so
    /// the retry re-runs the agent instead of dropping the message).
    /// </summary>
    Task<bool> IsMarkedAsync(
        string eventKey,
        CancellationToken cancellationToken);
}
