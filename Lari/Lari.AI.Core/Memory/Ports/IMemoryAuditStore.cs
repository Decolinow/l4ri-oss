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

    /// <summary>The most entries the default <see cref="ListPageAsync"/> reads from <see cref="ListAsync"/>.</summary>
    public const int FallbackReadLimit = 50_000;

    /// <summary>
    /// Returns up to <paramref name="pageSize"/> entries of the tenant (of <paramref name="userId"/> only when it is not blank) strictly
    /// after <paramref name="after"/> in the total order <c>(Timestamp descending, Id descending)</c>: the keyset page of the audit list.
    /// The default reads at most <see cref="FallbackReadLimit"/> of the newest entries through <see cref="ListAsync"/> and pages over them
    /// in memory, so a host store that only implements <see cref="ListAsync"/> keeps working; the first-party stores override it with an
    /// indexed keyset query.
    /// </summary>
    async ValueTask<IReadOnlyList<MemoryAuditEntry>> ListPageAsync(
        string tenantId,
        string? userId,
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var rows = await ListAsync(tenantId, userId, FallbackReadLimit, cancellationToken).ConfigureAwait(false);
        return rows
            .Where(row => after is null
                || row.Timestamp < after.Timestamp
                || (row.Timestamp == after.Timestamp && row.Id.CompareTo(after.Id) < 0))
            .OrderByDescending(row => row.Timestamp)
            .ThenByDescending(row => row.Id)
            .Take(pageSize)
            .ToArray();
    }

    /// <summary>
    /// Lists the live write entries of the tenant older than <paramref name="olderThan"/>, for the retention sweep.
    /// </summary>
    ValueTask<IReadOnlyList<MemoryAuditEntry>> ListExpiredWritesAsync(
        string tenantId,
        DateTimeOffset olderThan,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// One page of <see cref="ListExpiredWritesAsync"/>: the live write entries of the tenant older than <paramref name="olderThan"/>,
    /// oldest first (ties by id), at most <paramref name="limit"/>, that come after the cursor (<paramref name="afterTimestamp"/>,
    /// <paramref name="afterId"/>) of the last entry of the previous page; no cursor starts at the oldest. A page shorter than
    /// <paramref name="limit"/> is the last one.
    /// </summary>
    /// <remarks>
    /// The default reads the whole list and cuts the page out of it, so a third-party store compiles and stays correct; the shipped
    /// stores override it and read only the page.
    /// </remarks>
    async ValueTask<IReadOnlyList<MemoryAuditEntry>> ListExpiredWritesPageAsync(
        string tenantId,
        DateTimeOffset olderThan,
        int limit,
        DateTimeOffset? afterTimestamp = null,
        Guid? afterId = null,
        CancellationToken cancellationToken = default)
    {
        var all = await ListExpiredWritesAsync(tenantId, olderThan, cancellationToken).ConfigureAwait(false);
        return all
            .Where(entry => afterTimestamp is not { } at
                || entry.Timestamp > at
                || (entry.Timestamp == at && afterId is { } id && entry.Id.CompareTo(id) > 0))
            .OrderBy(entry => entry.Timestamp)
            .ThenBy(entry => entry.Id)
            .Take(Math.Max(1, limit))
            .ToArray();
    }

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
    /// The ids among <paramref name="memoryIds"/> whose latest write entry in <paramref name="tenantId"/> is marked deleted. An id the
    /// tenant has no write entry for is not returned. The default asks <see cref="GetWriteEntryAsync"/> once per id; the first-party
    /// stores answer with one query.
    /// </summary>
    async ValueTask<IReadOnlyCollection<string>> GetDeletedMemoryIdsAsync(
        string tenantId,
        IReadOnlyCollection<string> memoryIds,
        CancellationToken cancellationToken = default)
    {
        var deleted = new List<string>();
        foreach (var memoryId in memoryIds.Distinct(StringComparer.Ordinal))
        {
            var entry = await GetWriteEntryAsync(tenantId, memoryId, cancellationToken).ConfigureAwait(false);
            if (entry?.DeletedAt is not null)
            {
                deleted.Add(memoryId);
            }
        }

        return deleted;
    }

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

    /// <summary>
    /// Adds <paramref name="tier"/> to <see cref="MemoryAuditEntry.Tiers"/> of the live write entries of
    /// <paramref name="memoryId"/>, for a write that reached a tier after the memory was saved (a queued vector write, a
    /// backfill, a re-embedding). An entry without a list of tiers is given the full-text tier as well, which every memory has.
    /// Adding a tier that is listed already changes nothing. The default implementation does nothing.
    /// </summary>
    ValueTask MarkTierWrittenAsync(
        string tenantId,
        string memoryId,
        MemoryTierKind tier,
        CancellationToken cancellationToken = default)
        => ValueTask.CompletedTask;

    /// <summary>
    /// Deletes the <c>Search</c> entries of every tenant recorded before <paramref name="olderThan"/>, for the retention of search audit rows
    /// (an entry holds only a hash and the length of the query). Write and delete entries are never removed here.
    /// </summary>
    /// <returns>The number of entries deleted.</returns>
    /// <remarks>A default member that deletes nothing, so a third-party store compiles; the shipped stores override it.</remarks>
    ValueTask<int> PurgeSearchEntriesAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);
}
