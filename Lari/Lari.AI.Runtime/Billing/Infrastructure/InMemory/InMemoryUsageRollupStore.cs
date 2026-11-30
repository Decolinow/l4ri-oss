using System.Collections.Concurrent;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Runtime.Billing.Infrastructure.InMemory;

/// <summary>
/// In-memory <see cref="IUsageRollupStore"/> for tests and for hosts that choose to register it; it is not registered by default,
/// because a rollup that dies with the process is a cache with no value (rollups live in MongoDB or PostgreSQL).
/// A day is replaced as one immutable object, so a concurrent reader sees the old day or the new one.
/// </summary>
public sealed class InMemoryUsageRollupStore : IUsageRollupStore
{
    private sealed record StoredDay(UsageRollupDay Day, bool Dirty);

    private readonly ConcurrentDictionary<(string TenantId, DateOnly Day), StoredDay> _days = new();
    private readonly ConcurrentDictionary<string, UsageRollupTenantState> _tenants = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask ReplaceDayAsync(UsageRollupDay day, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(day);
        cancellationToken.ThrowIfCancellationRequested();
        _days[(day.TenantId, day.Day)] = new StoredDay(day with { Rows = day.Rows.ToArray() }, Dirty: false);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UsageRollupDayState>> ListDayStatesAsync(
        string tenantId, DateOnly from, DateOnly toInclusive, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<UsageRollupDayState> states = _days
            .Where(entry => entry.Key.TenantId == tenantId && entry.Key.Day >= from && entry.Key.Day <= toInclusive)
            .OrderBy(entry => entry.Key.Day)
            .Select(entry => new UsageRollupDayState(
                tenantId, entry.Key.Day, entry.Value.Day.SchemaVersion, entry.Value.Day.LedgerRows, entry.Value.Day.GenerationRows,
                entry.Value.Day.RolledAt, entry.Value.Dirty))
            .ToArray();
        return ValueTask.FromResult(states);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UsageRollupRow>> ListRowsAsync(
        string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<UsageRollupRow> rows = days
            .Distinct()
            .Order()
            .SelectMany(day => _days.TryGetValue((tenantId, day), out var stored) ? stored.Day.Rows : [])
            .ToArray();
        return ValueTask.FromResult(rows);
    }

    /// <inheritdoc />
    public ValueTask MarkDirtyAsync(string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var day in days)
        {
            // A day with no state is ignored: nothing to invalidate, and the job rolls unrolled days anyway.
            if (_days.TryGetValue((tenantId, day), out var stored)) _days[(tenantId, day)] = stored with { Dirty = true };
        }

        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<UsageRollupTenantState> GetTenantStateAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            _tenants.TryGetValue(tenantId, out var state) ? state : new UsageRollupTenantState(tenantId, null, null, null, default));
    }

    /// <inheritdoc />
    public ValueTask SaveTenantStateAsync(UsageRollupTenantState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        cancellationToken.ThrowIfCancellationRequested();
        _tenants[state.TenantId] = state;
        return ValueTask.CompletedTask;
    }
}
