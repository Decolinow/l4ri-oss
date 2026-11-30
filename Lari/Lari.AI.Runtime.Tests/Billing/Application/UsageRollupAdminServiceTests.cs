using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>The status and the manual recompute of the usage rollups.</summary>
public sealed class UsageRollupAdminServiceTests
{
    private const string Tenant = "t1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static DateOnly D(int day) => new(2026, 3, day);

    private static UsageRollupDay Rolled(int day, int schema = UsageRollupSchema.Current)
        => new(Tenant, D(day), schema, 3, 0, new DateTimeOffset(2026, 3, 20, 0, 0, 0, TimeSpan.Zero), []);

    [Fact]
    public async Task TheStatusSummarisesTheStoredDaysAndTheTenantState()
    {
        var rollups = new InMemoryUsageRollupStore();
        foreach (var day in new[] { 3, 4, 9 }) await rollups.ReplaceDayAsync(Rolled(day), Ct);
        await rollups.ReplaceDayAsync(Rolled(6, schema: UsageRollupSchema.Current + 1), Ct);
        await rollups.MarkDirtyAsync(Tenant, [D(4)], Ct);
        await rollups.ReplaceDayAsync(Rolled(2), Ct);
        await rollups.ReplaceDayAsync(Rolled(2) with { TenantId = "other-tenant" }, Ct); // another tenant never shows
        var pass = new DateTimeOffset(2026, 3, 21, 1, 0, 0, TimeSpan.Zero);
        await rollups.SaveTenantStateAsync(new UsageRollupTenantState(Tenant, pass, pass.AddHours(-3), D(2), pass), Ct);
        var service = new UsageRollupAdminService(rollups, new UsageAnalyticsOptions { RollupsEnabled = true });

        var status = await service.GetStatusAsync(Tenant, Ct);

        Assert.True(status.Enabled);
        Assert.True(status.StoreAvailable);
        Assert.Equal((pass, pass.AddHours(-3)), (status.LastPassAt, status.LastVerificationAt));
        Assert.Equal(5, status.RolledDays); // 2, 3, 4, 6 and 9
        Assert.Equal(2, status.DirtyDays); // 4 is dirty, 6 has another schema
        Assert.Equal((D(2), D(9), D(2)), (status.OldestRolledDay!.Value, status.NewestRolledDay!.Value, status.RawPurgedBefore!.Value));
    }

    [Fact]
    public async Task WithoutAStoreTheStatusSaysSoAndARecomputeIsRefused()
    {
        var service = new UsageRollupAdminService(null, new UsageAnalyticsOptions());

        var status = await service.GetStatusAsync(Tenant, Ct);
        var recompute = await service.RecomputeAsync(Tenant, D(1), D(2), Ct);

        Assert.False(status.StoreAvailable);
        Assert.False(status.Enabled);
        Assert.Equal(UsageRecomputeOutcome.NoStore, recompute.Outcome);
    }

    [Fact]
    public async Task ARecomputeMarksTheRolledDaysOfTheIntervalDirtyAndIgnoresTheOthers()
    {
        var rollups = new InMemoryUsageRollupStore();
        foreach (var day in new[] { 3, 4, 9 }) await rollups.ReplaceDayAsync(Rolled(day), Ct);
        var service = new UsageRollupAdminService(rollups, new UsageAnalyticsOptions { RollupsEnabled = true });

        var result = await service.RecomputeAsync(Tenant, D(3), D(6), Ct);

        Assert.Equal((UsageRecomputeOutcome.Marked, 2), (result.Outcome, result.MarkedDays));
        var states = await rollups.ListDayStatesAsync(Tenant, D(1), D(30), Ct);
        Assert.Equal([D(3), D(4)], states.Where(state => state.Dirty).Select(state => state.Day).ToArray());
        Assert.False(states.Single(state => state.Day == D(9)).Dirty);
    }

    [Fact]
    public async Task AnIntervalOverFourHundredDaysIsRefused_AndSoIsAnInvertedOne()
    {
        var service = new UsageRollupAdminService(new InMemoryUsageRollupStore(), new UsageAnalyticsOptions());

        var tooLong = await service.RecomputeAsync(Tenant, D(1), D(1).AddDays(400), Ct);
        var inverted = await service.RecomputeAsync(Tenant, D(9), D(1), Ct);
        var exactly = await service.RecomputeAsync(Tenant, D(1), D(1).AddDays(399), Ct);

        Assert.Equal(UsageRecomputeOutcome.IntervalTooLong, tooLong.Outcome);
        Assert.Equal(UsageRecomputeOutcome.IntervalTooLong, inverted.Outcome);
        Assert.Equal(UsageRecomputeOutcome.Marked, exactly.Outcome);
    }

    [Fact]
    public async Task AnIntervalThatStartsBeforeThePurgeWatermarkIsRefusedWithAMessage()
    {
        var rollups = new InMemoryUsageRollupStore();
        await rollups.SaveTenantStateAsync(new UsageRollupTenantState(Tenant, null, null, D(10), default), Ct);
        var service = new UsageRollupAdminService(rollups, new UsageAnalyticsOptions());

        var refused = await service.RecomputeAsync(Tenant, D(9), D(12), Ct);
        var allowed = await service.RecomputeAsync(Tenant, D(10), D(12), Ct);

        Assert.Equal(UsageRecomputeOutcome.BeforeRawPurge, refused.Outcome);
        Assert.Contains("2026-03-10", refused.Message);
        Assert.Equal(UsageRecomputeOutcome.Marked, allowed.Outcome);
    }
}
