using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Core.Memory.Ports;

/// <summary>Stores the memory audit trail: who wrote, searched or erased which memory.</summary>
public interface IMemoryAuditStore
{
    /// <summary>Appends an entry.</summary>
    ValueTask RecordAsync(MemoryAuditEntry entry, CancellationToken cancellationToken = default);

    /// <summary>Lists the entries of the tenant, optionally of one user, up to <paramref name="limit"/>.</summary>
    ValueTask<IReadOnlyList<MemoryAuditEntry>> ListAsync(
        string tenantId,
        string? userId,
        int limit,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the live write entries of the tenant older than <paramref name="olderThan"/>, for the retention sweep.
    /// </summary>
    ValueTask<IReadOnlyList<MemoryAuditEntry>> ListExpiredWritesAsync(
        string tenantId,
        DateTimeOffset olderThan,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the most recent write entry of <paramref name="memoryId"/> in <paramref name="tenantId"/>, or <c>null</c> when the
    /// tenant has none (another tenant's entries are never returned). The retention sweep uses it to find the agent that wrote
    /// a memory it only knows by id.
    /// </summary>
    ValueTask<MemoryAuditEntry?> GetWriteEntryAsync(
        string tenantId,
        string memoryId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The live write entries (not deleted) of the tenant that match <paramref name="query"/>, newest first, by a keyset cursor: no
    /// window of the newest entries. A durable store applies the keyset cursor, the user and the date range in the query and reads at most
    /// <see cref="MemoryMapQueryEvaluator.MaximumScan"/> matching rows before the filters on category, tags, agent and text; the page says when it stopped there
    /// (<see cref="MemoryMapPage.ScanTruncated"/>).
    /// </summary>
    ValueTask<MemoryMapPage> QueryLiveWritesAsync(string tenantId, MemoryMapQuery query, CancellationToken cancellationToken = default);

    /// <summary>The number of live memories of the tenant that match <paramref name="query"/> (its cursor and limit are ignored), grouped by <paramref name="by"/>. Grouping by user is answered by the store without the row cap; the other groupings read at most <see cref="MemoryMapQueryEvaluator.MaximumScan"/> rows and say so.</summary>
    ValueTask<MemoryMapGroupResult> CountLiveWritesAsync(
        string tenantId, MemoryMapQuery query, MemoryMapGroupBy by, CancellationToken cancellationToken = default);

    /// <summary>
    /// Redacts the query excerpt of search entries: every <see cref="MemoryAuditAction.Search"/> entry of
    /// <paramref name="tenantId"/> (of <paramref name="userId"/> only when it is set, and older than
    /// <paramref name="olderThan"/> only when it is set) that is not yet redacted gets
    /// <see cref="MemoryAuditEntry.RedactedSearchDetail"/> as its <see cref="MemoryAuditEntry.Detail"/> and
    /// <paramref name="redactedAt"/> as its <see cref="MemoryAuditEntry.DeletedAt"/>. The rest of the entry (who, when, strategy,
    /// scores) is kept. Returns the number of entries changed, so a second call changes nothing and returns 0. Another tenant's
    /// entries are never touched, even for the same user id. The redaction is part of the contract, like the one of
    /// <see cref="MarkDeletedAsync"/>.
    /// </summary>
    ValueTask<int> RedactSearchDetailsAsync(
        string tenantId,
        string? userId,
        DateTimeOffset? olderThan,
        DateTimeOffset redactedAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks the live write entries of <paramref name="memoryId"/> as deleted at <paramref name="deletedAt"/> and
    /// replaces their <see cref="MemoryAuditEntry.Detail"/> with <see cref="MemoryAuditEntry.DeletedDetail"/>, so the
    /// excerpt of the memory content does not outlive the memory. The redaction is part of the contract.
    /// </summary>
    ValueTask MarkDeletedAsync(
        string tenantId,
        string memoryId,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken = default);
}
