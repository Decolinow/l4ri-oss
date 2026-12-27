using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;

namespace Lari.AI.Runtime.Memory.Infrastructure.InMemory;

/// <summary>A memory audit store that keeps entries in memory, for a single process.</summary>
public sealed class InMemoryMemoryAuditStore : IMemoryAuditStore
{
    private readonly object _gate = new();
    private readonly List<MemoryAuditEntry> _entries = [];

    /// <inheritdoc />
    public ValueTask RecordAsync(MemoryAuditEntry entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            _entries.Add(entry);
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask MarkTierWrittenAsync(
        string tenantId, string memoryId, MemoryTierKind tier, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            for (var index = 0; index < _entries.Count; index++)
            {
                var entry = _entries[index];
                if (entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                    && entry.Action == MemoryAuditAction.Write
                    && entry.DeletedAt is null
                    && string.Equals(entry.MemoryId, memoryId, StringComparison.Ordinal))
                {
                    _entries[index] = entry.WithTier(tier);
                }
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MemoryAuditEntry>> ListAsync(
        string tenantId,
        string? userId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<MemoryAuditEntry> matches = _entries
                .Where(entry => entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(userId)
                        || entry.UserId.Equals(userId, StringComparison.Ordinal)))
                .OrderByDescending(entry => entry.Timestamp)
                .Take(Math.Max(1, limit))
                .ToArray();
            return ValueTask.FromResult(matches);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MemoryAuditEntry>> ListPageAsync(
        string tenantId,
        string? userId,
        Lari.AI.Core.Billing.Domain.UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<MemoryAuditEntry> page = _entries
                .Where(entry => entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(userId)
                        || entry.UserId.Equals(userId, StringComparison.Ordinal))
                    && (after is null
                        || entry.Timestamp < after.Timestamp
                        || (entry.Timestamp == after.Timestamp && entry.Id.CompareTo(after.Id) < 0)))
                .OrderByDescending(entry => entry.Timestamp)
                .ThenByDescending(entry => entry.Id)
                .Take(pageSize)
                .ToArray();
            return ValueTask.FromResult(page);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MemoryAuditEntry>> ListExpiredWritesAsync(
        string tenantId,
        DateTimeOffset olderThan,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<MemoryAuditEntry> matches = _entries
                .Where(entry => entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                    && entry.Action == MemoryAuditAction.Write
                    && entry.DeletedAt is null
                    && entry.Timestamp < olderThan)
                .ToArray();
            return ValueTask.FromResult(matches);
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<MemoryAuditEntry>> ListExpiredWritesPageAsync(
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

    /// <inheritdoc />
    public ValueTask<MemoryMapPage> QueryLiveWritesAsync(
        string tenantId, MemoryMapQuery query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(MemoryMapQueryEvaluator.Query(_entries, tenantId, query));
        }
    }

    /// <inheritdoc />
    public ValueTask<MemoryMapGroupResult> CountLiveWritesAsync(
        string tenantId, MemoryMapQuery query, MemoryMapGroupBy by, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(MemoryMapQueryEvaluator.Count(_entries, tenantId, query, by));
        }
    }

    /// <inheritdoc />
    public ValueTask<int> RedactSearchDetailsAsync(
        string tenantId,
        string? userId,
        DateTimeOffset? olderThan,
        DateTimeOffset redactedAt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var changed = 0;
        lock (_gate)
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry.Action == MemoryAuditAction.Search
                    && entry.DeletedAt is null
                    && entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                    && (userId is null || entry.UserId.Equals(userId, StringComparison.Ordinal))
                    && (olderThan is null || entry.Timestamp < olderThan))
                {
                    _entries[i] = entry with { DeletedAt = redactedAt, Detail = MemoryAuditEntry.RedactedSearchDetail };
                    changed++;
                }
            }
        }

        return ValueTask.FromResult(changed);
    }

    /// <inheritdoc />
    public ValueTask<int> PurgeSearchEntriesAsync(DateTimeOffset olderThan, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(_entries.RemoveAll(entry => entry.Action == MemoryAuditAction.Search && entry.Timestamp < olderThan));
        }
    }

    /// <inheritdoc />
    public ValueTask<MemoryAuditEntry?> GetWriteEntryAsync(
        string tenantId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var match = _entries
                .Where(entry => entry.Action == MemoryAuditAction.Write
                    && entry.MemoryId == memoryId
                    && entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(entry => entry.Timestamp)
                .ThenBy(entry => entry.DeletedAt is not null)
                .FirstOrDefault();
            return ValueTask.FromResult(match);
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyCollection<string>> GetDeletedMemoryIdsAsync(
        string tenantId,
        IReadOnlyCollection<string> memoryIds,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var wanted = memoryIds.ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            IReadOnlyCollection<string> deleted = _entries
                .Where(entry => entry.Action == MemoryAuditAction.Write
                    && entry.MemoryId is { } id && wanted.Contains(id)
                    && entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase))
                .GroupBy(entry => entry.MemoryId!, StringComparer.Ordinal)
                .Where(group => group.OrderByDescending(entry => entry.Timestamp).ThenBy(entry => entry.DeletedAt is not null).First().DeletedAt is not null)
                .Select(group => group.Key)
                .ToArray();
            return ValueTask.FromResult(deleted);
        }
    }

    /// <inheritdoc />
    public ValueTask MarkDeletedAsync(
        string tenantId,
        string memoryId,
        DateTimeOffset deletedAt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (entry.Action == MemoryAuditAction.Write
                    && entry.DeletedAt is null
                    && entry.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                    && entry.MemoryId == memoryId)
                {
                    _entries[i] = entry with { DeletedAt = deletedAt, Detail = MemoryAuditEntry.DeletedDetail };
                }
            }
        }

        return ValueTask.CompletedTask;
    }
}
