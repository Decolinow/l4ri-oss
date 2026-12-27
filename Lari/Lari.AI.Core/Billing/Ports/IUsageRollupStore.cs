using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// Durable store of the daily usage rollups: one rolled day per tenant and UTC day, written by the rollup job and read by the usage
/// report and by the budgets. A rollup is a pure function of the raw rows of its day, so it can always be dropped and rebuilt. Only
/// the MongoDB and PostgreSQL stores implement this port; a host with neither reads raw rows.
/// </summary>
public interface IUsageRollupStore
{
    /// <summary>
    /// Writes the day, atomically: a reader sees the old day or the new one, never a mix of both. A day that already exists is replaced,
    /// and the replaced day is clean (<see cref="UsageRollupDayState.Dirty"/> false).
    /// </summary>
    ValueTask ReplaceDayAsync(UsageRollupDay day, CancellationToken cancellationToken = default);

    /// <summary>The states of the rolled days inside <paramref name="from"/> and <paramref name="toInclusive"/>, oldest day first. A day with no state was never rolled.</summary>
    ValueTask<IReadOnlyList<UsageRollupDayState>> ListDayStatesAsync(
        string tenantId, DateOnly from, DateOnly toInclusive, CancellationToken cancellationToken = default);

    /// <summary>The rows of the listed days (rows of days that were never rolled are absent). It does not check the state: the caller reads only clean days.</summary>
    ValueTask<IReadOnlyList<UsageRollupRow>> ListRowsAsync(
        string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default);

    /// <summary>
    /// The budget figures of the listed days, summed over the days per kind, user, agent and currency (see <see cref="UsageRollupSum.Fold"/>).
    /// The default reads the rows and sums them in the application; a store that can merge the day documents itself overrides it.
    /// </summary>
    async ValueTask<IReadOnlyList<UsageRollupSum>> SumRowsAsync(
        string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
        => UsageRollupSum.Fold(await ListRowsAsync(tenantId, days, cancellationToken));

    /// <summary>
    /// The rows of the listed days for the usage report (see <see cref="UsageRollupMergedRows"/>). The default hands the rows out as both
    /// views; a store that can merge the day documents itself overrides it.
    /// </summary>
    async ValueTask<UsageRollupMergedRows> MergeRowsAsync(
        string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default)
    {
        var rows = await ListRowsAsync(tenantId, days, cancellationToken);
        return new UsageRollupMergedRows(rows, rows);
    }

    /// <summary>Marks the days dirty, so the job rolls them again and readers fall back to raw rows meanwhile. A day with no state is ignored.</summary>
    ValueTask MarkDirtyAsync(string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default);

    /// <summary>The job's state of the tenant (an empty state with null instants when the tenant was never visited).</summary>
    ValueTask<UsageRollupTenantState> GetTenantStateAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Saves the rollup state of a tenant.</summary>
    ValueTask SaveTenantStateAsync(UsageRollupTenantState state, CancellationToken cancellationToken = default);
}
