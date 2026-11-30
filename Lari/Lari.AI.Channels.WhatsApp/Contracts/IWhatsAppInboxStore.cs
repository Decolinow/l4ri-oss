namespace Lari.AI.Channels.WhatsApp.Contracts;

/// <summary>
/// Worker-side view of the webhook inbox. Mirrors the processing columns of
/// the <c>whatsapp_webhook_inbox</c> table (<c>processing_at</c>,
/// <c>processed_at</c>, <c>attempts</c>, <c>last_error</c>) so the worker
/// pipeline runs against the same contract the PostgreSQL schema describes.
/// </summary>
public interface IWhatsAppInboxStore
{
    /// <summary>
    /// Returns up to <paramref name="maxBatchSize"/> payloads that have not
    /// been processed and have not exceeded <paramref name="maxAttempts"/>
    /// failed attempts, ordered by <c>ReceivedAt</c>. Payloads currently being
    /// processed are excluded so concurrent drains do not double-process.
    /// </summary>
    Task<IReadOnlyList<StoredWebhook>> GetUnprocessedAsync(
        int maxBatchSize,
        int maxAttempts,
        CancellationToken cancellationToken);

    /// <summary>Records a payload as successfully processed.</summary>
    Task MarkProcessedAsync(
        string payloadHash,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records a failed processing attempt with an error description. The
    /// payload stays eligible for retry until it exceeds the attempt limit.
    /// </summary>
    Task MarkFailedAsync(
        string payloadHash,
        string error,
        CancellationToken cancellationToken);

    /// <summary>
    /// Releases a payload's in-flight claim without recording success or
    /// failure, so it remains eligible for a later batch. Used by the worker
    /// to defer a conversation's messages that are still inside the
    /// aggregation (debounce) window; does not increment
    /// the attempt counter.
    /// </summary>
    Task ReleaseAsync(
        string payloadHash,
        CancellationToken cancellationToken);
}
