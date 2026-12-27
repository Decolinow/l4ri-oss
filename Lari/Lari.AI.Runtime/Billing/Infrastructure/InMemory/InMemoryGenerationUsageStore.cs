using System.Collections.Concurrent;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Runtime.Billing.Infrastructure.InMemory;

/// <summary>
/// Generic process-local fallback for <see cref="IGenerationUsageStore"/>.
/// Hosts register it through
/// <c>GenerationBillingServiceExtensions.AddGenerationCostTracking</c>;
/// <c>TryAddSingleton</c> preserves a custom or persisted store registered
/// by the host.
/// </summary>
public sealed class InMemoryGenerationUsageStore : IGenerationUsageStore
{
    private readonly ConcurrentDictionary<Guid, GenerationUsageRecord> _records = [];
    private readonly ConcurrentDictionary<(string Tenant, string Key), byte> _keys = new();

    /// <inheritdoc />
    public ValueTask RecordAsync(GenerationUsageRecord record, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrWhiteSpace(record.IdempotencyKey)
            && !_keys.TryAdd((record.TenantId.ToUpperInvariant(), record.IdempotencyKey), 0))
        {
            return ValueTask.CompletedTask;
        }

        _records.TryAdd(record.Id, record.Timestamp == default ? record with { Timestamp = DateTimeOffset.UtcNow } : record);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask<bool> ReplaceUnpricedAsync(
        string tenantId, Guid unpricedId, IReadOnlyList<GenerationUsageRecord> replacements, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_records.TryGetValue(unpricedId, out var existing)
            || !existing.Unpriced
            || !string.Equals(existing.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var replacement in replacements) await RecordAsync(replacement, cancellationToken);
        return _records.TryRemove(unpricedId, out _);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<GenerationUsageRecord>> ListAsync(
        string tenantId,
        string? userId = null,
        string? providerName = null,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        int limit = 5_000,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var rows = _records.Values.Where(record =>
                string.Equals(record.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                && (userId is null || string.Equals(record.UserId, userId, StringComparison.OrdinalIgnoreCase))
                && (providerName is null || string.Equals(record.LineItem.ProviderName, providerName, StringComparison.OrdinalIgnoreCase))
                && (since is null || record.CreatedAt >= since)
                && (until is null || record.CreatedAt <= until))
            .OrderBy(record => record.CreatedAt)
            .Take(limit)
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<GenerationUsageRecord>>(rows);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<GenerationUsageTotal>> SumAsync(
        string tenantId,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var totals = _records.Values
            .Where(record =>
                string.Equals(record.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                && (since is null || record.Timestamp >= since)
                && (until is null || record.Timestamp <= until))
            .GroupBy(record => (record.UserId, record.AgentId, record.LineItem.Currency))
            .Select(group => new GenerationUsageTotal(
                group.Key.UserId, group.Key.AgentId, group.Key.Currency, group.Sum(record => record.LineItem.TotalCost)))
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<GenerationUsageTotal>>(totals);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<GenerationUsageRecord>> ListPageAsync(
        string tenantId,
        DateTimeOffset? since,
        DateTimeOffset? until,
        UsagePageCursor? after,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var rows = _records.Values
            .Where(record =>
                string.Equals(record.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                && (since is null || record.Timestamp >= since)
                && (until is null || record.Timestamp <= until)
                && (after is null
                    || record.Timestamp > after.Timestamp
                    || (record.Timestamp == after.Timestamp && record.Id.CompareTo(after.Id) > 0)))
            .OrderBy(record => record.Timestamp)
            .ThenBy(record => record.Id)
            .Take(pageSize)
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<GenerationUsageRecord>>(rows);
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
            UsageRollupFold.FromGeneration(truncated ? window.Take((int)maxRows) : window), truncated));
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
    public ValueTask<int> DeleteBeforeAsync(string tenantId, DateTimeOffset before, int limit, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var doomed = _records.Values
            .Where(record => string.Equals(record.TenantId, tenantId, StringComparison.OrdinalIgnoreCase) && record.Timestamp < before)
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

    private IEnumerable<GenerationUsageRecord> InWindow(string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive)
        => _records.Values
            .Where(record => string.Equals(record.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
                && record.Timestamp >= since
                && record.Timestamp < untilExclusive)
            .OrderBy(record => record.Timestamp)
            .ThenBy(record => record.Id);
}
