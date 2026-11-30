using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// The contract of <see cref="IUsageExportStateStore"/>, run against every implementation: a day state round-trips field by field, a
/// save replaces the state of the same tenant, day and dataset, a list honours the range and the tenant, invalidating deletes the days
/// of every dataset and only those, and the status round-trips and is empty for an unknown tenant.
/// </summary>
public static class UsageExportStateStoreContract
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset ExportedAt = new(2026, 3, 11, 2, 31, 5, TimeSpan.Zero);
    private static readonly DateTimeOffset RolledAt = new(2026, 3, 11, 1, 2, 3, TimeSpan.Zero);

    private static string NewTenant() => "t-" + Guid.NewGuid().ToString("N");

    private static UsageExportDayState State(
        string tenant, int day, UsageExportDataset dataset = UsageExportDataset.Ledger, long rows = 11, int version = 1, DateTimeOffset? rolledAt = null)
        => new(tenant, new DateOnly(2026, 3, day), dataset, rows, 2, version, ExportedAt, rolledAt, UsageExportSchema.Current);

    private static bool Close(DateTimeOffset? left, DateTimeOffset? right)
        => left is null ? right is null : right is not null && (left.Value - right.Value).Duration() < TimeSpan.FromSeconds(1);

    public static async Task ADayStateRoundTripsFieldByFieldAsync(IUsageExportStateStore store)
    {
        var tenant = NewTenant();
        await store.SaveDayAsync(State(tenant, 10, UsageExportDataset.Rollup, rows: 123_456_789_012, version: 3, rolledAt: RolledAt), Ct);

        var read = Assert.Single(await store.ListDaysAsync(tenant, new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 10), Ct));
        Assert.Equal((tenant, new DateOnly(2026, 3, 10), UsageExportDataset.Rollup, 123_456_789_012L, 2, 3, UsageExportSchema.Current),
            (read.TenantId, read.Day, read.Dataset, read.Rows, read.Parts, read.ManifestVersion, read.SchemaVersion));
        Assert.True(Close(ExportedAt, read.ExportedAt));
        Assert.True(Close(RolledAt, read.SourceRolledAt));
    }

    public static async Task ANullRolledAtStaysNullAsync(IUsageExportStateStore store)
    {
        var tenant = NewTenant();
        await store.SaveDayAsync(State(tenant, 10), Ct);

        Assert.Null(Assert.Single(await store.ListDaysAsync(tenant, new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 10), Ct)).SourceRolledAt);
    }

    public static async Task ASaveReplacesTheStateOfTheSameDayAndDatasetAsync(IUsageExportStateStore store)
    {
        var tenant = NewTenant();
        await store.SaveDayAsync(State(tenant, 10, rows: 5, version: 1), Ct);
        await store.SaveDayAsync(State(tenant, 10, UsageExportDataset.Generation, rows: 9), Ct);
        await store.SaveDayAsync(State(tenant, 10, rows: 7, version: 2), Ct);

        var states = await store.ListDaysAsync(tenant, new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 10), Ct);
        Assert.Equal(2, states.Count);
        var ledger = states.Single(state => state.Dataset == UsageExportDataset.Ledger);
        Assert.Equal((7L, 2), (ledger.Rows, ledger.ManifestVersion));
        Assert.Equal(9L, states.Single(state => state.Dataset == UsageExportDataset.Generation).Rows);
    }

    public static async Task ListsHonourTheRangeAndTheTenantAsync(IUsageExportStateStore store)
    {
        var tenant = NewTenant();
        var other = NewTenant();
        foreach (var day in new[] { 8, 9, 10, 11, 12 }) await store.SaveDayAsync(State(tenant, day), Ct);
        await store.SaveDayAsync(State(other, 10), Ct);

        var states = await store.ListDaysAsync(tenant, new DateOnly(2026, 3, 9), new DateOnly(2026, 3, 11), Ct);

        Assert.Equal([9, 10, 11], states.Select(state => state.Day.Day).ToArray());
        Assert.All(states, state => Assert.Equal(tenant, state.TenantId));
        Assert.Empty(await store.ListDaysAsync(NewTenant(), new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), Ct));
    }

    public static async Task InvalidatingDeletesTheDaysOfEveryDatasetAndOnlyThoseAsync(IUsageExportStateStore store)
    {
        var tenant = NewTenant();
        var other = NewTenant();
        foreach (var day in new[] { 9, 10 })
        {
            foreach (var dataset in Enum.GetValues<UsageExportDataset>()) await store.SaveDayAsync(State(tenant, day, dataset), Ct);
        }

        await store.SaveDayAsync(State(other, 10), Ct);

        await store.InvalidateDaysAsync(tenant, [new DateOnly(2026, 3, 10), new DateOnly(2026, 3, 20)], Ct);

        var left = await store.ListDaysAsync(tenant, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), Ct);
        Assert.Equal([9, 9, 9], left.Select(state => state.Day.Day).ToArray());
        Assert.Single(await store.ListDaysAsync(other, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), Ct));

        await store.InvalidateDaysAsync(tenant, [], Ct);
        Assert.Equal(3, (await store.ListDaysAsync(tenant, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 31), Ct)).Count);
    }

    public static async Task TheStatusRoundTripsAndIsEmptyForAnUnknownTenantAsync(IUsageExportStateStore store)
    {
        var tenant = NewTenant();
        var empty = await store.GetStatusAsync(tenant, Ct);
        Assert.Equal((tenant, null, null, null, 0L, 0L), (empty.TenantId, empty.LastRunAt, empty.LastSuccessAt, empty.LastError, empty.FilesWritten, empty.RowsWritten));

        await store.SaveStatusAsync(new UsageExportStatus(tenant, ExportedAt, RolledAt, "boom", 12, 3_000_000_000), Ct);
        var read = await store.GetStatusAsync(tenant, Ct);
        Assert.Equal((tenant, "boom", 12L, 3_000_000_000L), (read.TenantId, read.LastError, read.FilesWritten, read.RowsWritten));
        Assert.True(Close(ExportedAt, read.LastRunAt));
        Assert.True(Close(RolledAt, read.LastSuccessAt));

        await store.SaveStatusAsync(new UsageExportStatus(tenant, ExportedAt, ExportedAt, null, 1, 2), Ct);
        var replaced = await store.GetStatusAsync(tenant, Ct);
        Assert.Null(replaced.LastError);
        Assert.Equal((1L, 2L), (replaced.FilesWritten, replaced.RowsWritten));
        Assert.Equal(empty.LastRunAt, (await store.GetStatusAsync(NewTenant(), Ct)).LastRunAt);
    }
}
