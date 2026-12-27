using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Billing.Infrastructure.InMemory;

/// <summary>
/// In-memory <see cref="IEmbeddingUsageStore"/> mirroring
/// <see cref="InMemoryBudgetStore"/>'s tenant-scoped, sorted-list semantics.
/// </summary>
public sealed class InMemoryEmbeddingUsageStore : IEmbeddingUsageStore
{
    // Keyed by row id: a row written twice (a replay of the outbox) is stored once, like the durable stores.
    private readonly ConcurrentDictionary<Guid, EmbeddingUsageRecord> _records = new();

    /// <inheritdoc />
    public ValueTask RecordAsync(
        EmbeddingUsageRecord record,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // A record without a timestamp is stamped once here so its position in the keyset order never moves.
        _records.TryAdd(record.Id, record.Timestamp == default ? record with { Timestamp = DateTimeOffset.UtcNow } : record);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
        string tenantId,
        string? userId = null,
        string? agentId = null,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 5000,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var records = _records.Values
            .Where(record =>
                record.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                && (userId is null
                    || record.UserId?.Equals(userId, StringComparison.OrdinalIgnoreCase) == true)
                && (agentId is null
                    || record.AgentId?.Equals(agentId, StringComparison.OrdinalIgnoreCase) == true)
                && (since is null || record.CreatedAt >= since)
                && (until is null || record.CreatedAt <= until))
            .OrderBy(record => record.CreatedAt)
            .Take(limit)
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<EmbeddingUsageRecord>>(records);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListByBrandAsync(
        string tenantId,
        string brandId,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 5000,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(brandId);
        var records = _records.Values
            .Where(record =>
                record.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                && record.BrandId?.Equals(brandId, StringComparison.OrdinalIgnoreCase) == true
                && (since is null || record.CreatedAt >= since)
                && (until is null || record.CreatedAt <= until))
            .OrderBy(record => record.CreatedAt)
            .Take(limit)
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<EmbeddingUsageRecord>>(records);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<RunCostSummary>> SumCostByRunAsync(
        string tenantId,
        IReadOnlyCollection<string> runIds,
        DateTimeOffset since,
        DateTimeOffset until,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var wanted = runIds.ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<RunCostSummary> sums = wanted.Count == 0
            ? []
            : _records.Values
                .Where(record => record.TenantId.Equals(tenantId, StringComparison.Ordinal)
                    && record.CreatedAt >= since && record.CreatedAt <= until
                    && record.RunId is not null && wanted.Contains(record.RunId) && record.Cost is not null)
                .GroupBy(record => (RunId: record.RunId!, Currency: string.IsNullOrWhiteSpace(record.Currency) ? "USD" : record.Currency.Trim()))
                .Select(group => new RunCostSummary(group.Key.RunId, group.Key.Currency, group.Sum(record => record.Cost!.Value), group.Any(record => record.IsEstimated)))
                .ToArray();
        return ValueTask.FromResult(sums);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListPageAsync(
        string tenantId,
        DateTimeOffset? since,
        DateTimeOffset? until,
        UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var records = _records.Values
            .Where(record =>
                record.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                && (since is null || record.Timestamp >= since)
                && (until is null || record.Timestamp <= until)
                && (after is null
                    || record.Timestamp > after.Timestamp
                    || (record.Timestamp == after.Timestamp && record.Id.CompareTo(after.Id) > 0)))
            .OrderBy(record => record.Timestamp)
            .ThenBy(record => record.Id)
            .Take(pageSize)
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<EmbeddingUsageRecord>>(records);
    }

    /// <inheritdoc />
    public ValueTask<UsageAggregateResult> AggregateAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        long maxRows = 5_000_000,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var window = InWindow(tenantId, since, untilExclusive).Take(checked((int)Math.Min(maxRows, int.MaxValue - 1)) + 1).ToArray();
        var truncated = window.Length > maxRows;
        return ValueTask.FromResult(new UsageAggregateResult(
            UsageRollupFold.FromLedger(truncated ? window.Take((int)maxRows) : window), truncated));
    }

    /// <inheritdoc />
    public ValueTask<UsageReconciliationAggregate> AggregateForReconciliationAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        long maxRows = 5_000_000,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var window = InWindow(tenantId, since, untilExclusive).Take(checked((int)Math.Min(maxRows, int.MaxValue - 1)) + 1).ToArray();
        var truncated = window.Length > maxRows;
        return ValueTask.FromResult(new UsageReconciliationAggregate(
            UsageReconciliationFold.FromLedger(truncated ? window.Take((int)maxRows) : window), truncated));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UsageLedgerTotal>> SumAsync(
        string tenantId,
        DateTimeOffset? since = null,
        DateTimeOffset? untilExclusive = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(UsageRollupFold.SumLedger(InWindow(tenantId, since, untilExclusive)));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UsageLedgerTotal>> SumByBrandAsync(
        string tenantId,
        string brandId,
        DateTimeOffset? since = null,
        DateTimeOffset? untilExclusive = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(brandId);
        return ValueTask.FromResult(UsageRollupFold.SumLedger(InWindow(tenantId, since, untilExclusive)
            .Where(record => record.BrandId?.Equals(brandId, StringComparison.OrdinalIgnoreCase) == true)));
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UsageDayCount>> CountByDayAsync(
        string tenantId,
        DateTimeOffset since,
        DateTimeOffset untilExclusive,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            UsageRollupFold.CountByDay(InWindow(tenantId, since, untilExclusive).Select(record => record.Timestamp)));
    }

    /// <inheritdoc />
    public ValueTask<UsageLedgerBounds?> GetBoundsAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rows = InWindow(tenantId, null, null).Select(record => record.Timestamp).ToArray();
        return ValueTask.FromResult<UsageLedgerBounds?>(rows.Length == 0 ? null : new UsageLedgerBounds(rows.Min(), rows.Max()));
    }

    /// <inheritdoc />
    public ValueTask<int> UpdateCostsAsync(
        string tenantId,
        IReadOnlyList<UsageCostUpdate> updates,
        DateTimeOffset repricedAt,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var changed = 0;
        foreach (var update in updates)
        {
            if (_records.TryGetValue(update.Id, out var current)
                && current.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                && _records.TryUpdate(update.Id, current with { Cost = update.Cost, Currency = update.Currency, RepricedAt = repricedAt }, current))
            {
                changed++;
            }
        }

        return ValueTask.FromResult(changed);
    }

    /// <inheritdoc />
    public ValueTask<int> DeleteBeforeAsync(string tenantId, DateTimeOffset before, int limit, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var doomed = _records.Values
            .Where(record => record.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase) && record.Timestamp < before)
            .OrderBy(record => record.Timestamp)
            .ThenBy(record => record.Id)
            .Take(Math.Max(0, limit))
            .ToArray();
        return ValueTask.FromResult(doomed.Count(record => _records.TryRemove(record.Id, out _)));
    }

    /// <inheritdoc />
    public bool SupportsDeleteByIds => true;

    /// <inheritdoc />
    public ValueTask<int> DeleteByIdsAsync(string tenantId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var deleted = ids.Count(id => _records.TryGetValue(id, out var record)
            && string.Equals(record.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
            && _records.TryRemove(id, out _));
        return ValueTask.FromResult(deleted);
    }

    private IEnumerable<EmbeddingUsageRecord> InWindow(string tenantId, DateTimeOffset? since, DateTimeOffset? untilExclusive)
        => _records.Values
            .Where(record => record.TenantId.Equals(tenantId, StringComparison.OrdinalIgnoreCase)
                && (since is null || record.Timestamp >= since)
                && (untilExclusive is null || record.Timestamp < untilExclusive))
            .OrderBy(record => record.Timestamp)
            .ThenBy(record => record.Id);
}
