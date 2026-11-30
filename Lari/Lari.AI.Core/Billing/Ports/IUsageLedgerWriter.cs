using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// The only way the runtime writes the usage ledger. A ledger write that fails is retried and, when the store stays down,
/// parked in a durable outbox that is replayed later, so a chat run is never failed (and a billed call never lost) because
/// the ledger store is briefly unavailable. Every writer of the ledger (the model loop, the CLI attempt, the embedding
/// tracker and the supporting-call recorder) goes through it, so the guarantee is the same everywhere.
/// </summary>
public interface IUsageLedgerWriter
{
    /// <summary>
    /// Writes the row. Never throws except for the cancellation of a caller that passed a cancellable token (the row is parked
    /// first). Stamps <see cref="EmbeddingUsageRecord.Timestamp"/> when it is the default. Returns after the store write
    /// succeeded or the row is in the durable outbox.
    /// </summary>
    ValueTask WriteAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="WriteAsync"/> that also says where the row went, so the caller can decide how to release a budget hold:
    /// <see cref="UsageLedgerWriteOutcome.Parked"/> means the row is only in the outbox and cannot be read by a budget check yet. The default
    /// writes and reports <see cref="UsageLedgerWriteOutcome.Stored"/>; <c>UsageLedgerWriter</c> overrides it.
    /// </summary>
    async ValueTask<UsageLedgerWriteOutcome> WriteWithOutcomeAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default)
    {
        await WriteAsync(record, cancellationToken).ConfigureAwait(false);
        return UsageLedgerWriteOutcome.Stored;
    }
}

/// <summary>Where a ledger row went.</summary>
public enum UsageLedgerWriteOutcome
{
    /// <summary>The store took the row (or there is no ledger to write).</summary>
    Stored = 0,

    /// <summary>The store did not answer and the row is in the durable outbox, replayed later.</summary>
    Parked = 1,

    /// <summary>The row is in neither the store nor the outbox.</summary>
    Lost = 2,
}
