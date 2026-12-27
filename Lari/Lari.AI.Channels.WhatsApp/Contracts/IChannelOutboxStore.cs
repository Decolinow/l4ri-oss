using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Domain;

namespace Lari.AI.Channels.WhatsApp.Contracts;

/// <summary>
/// Durable outbox for outbound channel messages. Agent
/// results are enqueued here; a delivery worker reads due entries, hands them
/// to an <see cref="Lari.AI.Channels.Ports.IChannelOutboundSender"/>, and
/// records acceptance or schedules a retry. Delivery confirmations arrive
/// later through status webhooks. Mirrors the <c>channel_message_outbox</c>
/// table shape.
/// </summary>
public interface IChannelOutboxStore
{
    /// <summary>Adds a new entry in <c>Pending</c> status with zero attempts.</summary>
    /// <param name="envelope">The message and its service-window snapshot.</param>
    /// <param name="now">Creation time recorded on the entry.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The id of the new entry.</returns>
    Task<Guid> EnqueueAsync(
        ChannelOutboxEnvelope envelope,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns up to <paramref name="maxBatchSize"/> entries due for delivery
    /// at <paramref name="now"/> (pending, or failed and past their retry
    /// time), ordered by <c>CreatedAt</c>. A failed entry with no retry time
    /// is a failure a status webhook reported for an accepted message: it is
    /// terminal and never returned, so the message is not sent a second time
    /// (see <c>OutboxStatusTransition.IsDue</c>).
    /// </summary>
    Task<IReadOnlyList<ChannelOutboxEntry>> GetPendingAsync(
        int maxBatchSize,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>Loads one entry.</summary>
    /// <param name="id">The entry id.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The entry, or <c>null</c> when it does not exist.</returns>
    Task<ChannelOutboxEntry?> GetByIdAsync(
        Guid id,
        CancellationToken cancellationToken);

    /// <summary>Claims an entry for a delivery attempt (increments attempts).</summary>
    Task MarkSendingAsync(
        Guid id,
        CancellationToken cancellationToken);

    /// <summary>Records that the transport accepted the message (<c>POST</c> returned 200).</summary>
    Task MarkAcceptedAsync(
        Guid id,
        string providerMessageId,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records a failed send attempt. When attempts reach
    /// <paramref name="maxAttempts"/> the entry is dead-lettered; otherwise it
    /// is rescheduled with a deterministic exponential backoff.
    /// </summary>
    Task MarkSendFailedAsync(
        Guid id,
        string? errorCode,
        string errorDescription,
        DateTimeOffset now,
        int maxAttempts,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves an entry straight to <c>DeadLetter</c>, without a retry. Used for
    /// failures that must not be re-sent: non-transient provider rejections, and
    /// ambiguous transport failures where the provider may already have accepted
    /// the message. The entry needs operator review instead of automatic delivery.
    /// </summary>
    Task MarkDeadLetterAsync(
        Guid id,
        string? errorCode,
        string errorDescription,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reschedules an entry (e.g. held by the 24-hour window policy) and records why in
    /// <see cref="ChannelOutboxEntry.HoldReason"/>, until the next attempt or a new service window.
    /// </summary>
    Task HoldAsync(
        Guid id,
        DateTimeOffset nextAttemptAt,
        string? reason,
        CancellationToken cancellationToken);

    /// <summary>Reschedules an entry without recording a reason.</summary>
    Task HoldAsync(
        Guid id,
        DateTimeOffset nextAttemptAt,
        CancellationToken cancellationToken)
        => HoldAsync(id, nextAttemptAt, null, cancellationToken);

    /// <summary>
    /// Refreshes the service window snapshot on not-yet-delivered entries of a
    /// conversation. A new customer message reopens the
    /// 24-hour window, so previously held replies must become deliverable
    /// instead of being re-held forever against the stale snapshot. Held
    /// (pending) entries are made due again; transport backoff on failed
    /// entries is preserved.
    /// </summary>
    Task RefreshServiceWindowAsync(
        Guid conversationId,
        DateTimeOffset windowExpiresAt,
        CancellationToken cancellationToken);

    /// <summary>
    /// Applies a delivery status update (sent/delivered/read/failed) to the
    /// entry with the matching <c>ProviderMessageId</c>, preserving monotonic
    /// transitions.
    /// </summary>
    Task ApplyStatusUpdateAsync(
        ChannelStatusUpdate update,
        CancellationToken cancellationToken);
}
