using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// Raw-row retention: a day is deleted only when it is old enough, its rollup is clean and equal to the live counts, and the export holds
/// every row of it; days go oldest first as an unbroken run, the watermark advances after each day, and the options refuse an unsafe setup.
/// </summary>
public sealed class UsageRetentionTests
{
    private const string Tenant = "t1";
    private static readonly DateTimeOffset Day0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static DateOnly D(int offset) => DateOnly.FromDateTime(Day0.AddDays(offset).UtcDateTime);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class World
    {
        public InMemoryEmbeddingUsageStore Ledger { get; } = new();
        public InMemoryGenerationUsageStore Generation { get; } = new();
        public InMemoryChatStore Sessions { get; } = new();
        public InMemoryUsageRollupStore Rollups { get; } = new();
        public InMemoryUsageExportStateStore Export { get; } = new();

        /// <summary>Day 60 at noon: with RawDays 40 the newest purgeable day is day 19.</summary>
        public Clock Clock { get; } = new(Day0.AddDays(60).AddHours(12));

        public UsageAnalyticsOptions Options { get; } = new() { RollupsEnabled = true, RetentionRawDays = 40, RetentionExportAvailable = true };

        public UsageRetentionService Service(bool withExport = true)
            => new(Rollups, Ledger, Generation, withExport ? Export : null, Options, Clock);

        public async Task LedgerRowAsync(int day, int hour = 5)
            => await Ledger.RecordAsync(new EmbeddingUsageRecord(
                Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 10, UserId: "u", Cost: 0.1m, Currency: "USD",
                Timestamp: Day0.AddDays(day).AddHours(hour)), Ct);

        public async Task GenerationRowAsync(int day)
            => await Generation.RecordAsync(new GenerationUsageRecord(
                Guid.NewGuid(), Tenant, new GenerationUsageLineItem("image:per_image", "p", 1m, 0.1m, 0.1m), UserId: "u", Timestamp: Day0.AddDays(day).AddHours(6)), Ct);

        public async Task RollAsync(int fromDay, int toDay)
        {
            var builder = new UsageRollupBuilder(Ledger, Generation, Sessions, Clock);
            for (var day = fromDay; day <= toDay; day++) await Rollups.ReplaceDayAsync(await builder.BuildDayAsync(Tenant, D(day), Ct), Ct);
        }

        public async Task ExportAsync(int day, UsageExportDataset dataset, long rows)
            => await Export.SaveDayAsync(new UsageExportDayState(Tenant, D(day), dataset, rows, 1, 1, Clock.GetUtcNow(), null, 1), Ct);

        public async Task<long> LedgerCountAsync()
            => (await Ledger.CountByDayAsync(Tenant, Day0.AddYears(-1), Day0.AddYears(1), Ct)).Sum(count => count.Rows);

        public async Task<long> GenerationCountAsync()
            => (await Generation.CountByDayAsync(Tenant, Day0.AddYears(-1), Day0.AddYears(1), Ct)).Sum(count => count.Rows);
    }

    private static async Task<World> ReadyWorldAsync()
    {
        // Ledger rows on days 0, 1 and 2, a generation row on day 1, one more ledger row on day 25 (inside the kept window), all rolled and exported.
        var world = new World();
        foreach (var day in new[] { 0, 1, 1, 2, 25 }) await world.LedgerRowAsync(day);
        await world.GenerationRowAsync(1);
        await world.RollAsync(0, 19);
        await world.ExportAsync(0, UsageExportDataset.Ledger, 1);
        await world.ExportAsync(1, UsageExportDataset.Ledger, 2);
        await world.ExportAsync(1, UsageExportDataset.Generation, 1);
        await world.ExportAsync(2, UsageExportDataset.Ledger, 1);
        return world;
    }

    [Fact]
    public async Task ADayIsDeletedWhenItIsOldEnoughRolledAndExported_AndTheWatermarkAdvances()
    {
        var world = await ReadyWorldAsync();

        var result = await world.Service().RunTenantAsync(Tenant, Ct);

        Assert.Equal(20, result.DaysPurged);
        Assert.Equal(5, result.RowsDeleted);
        Assert.Null(result.BlockedDay);
        Assert.Equal(1, await world.LedgerCountAsync());
        Assert.Equal(0, await world.GenerationCountAsync());
        Assert.Equal(D(20), (await world.Rollups.GetTenantStateAsync(Tenant, Ct)).RawPurgedBefore);
        // The rollups of the purged days stay: they are what the report reads from now on.
        Assert.Equal(20, (await world.Rollups.ListDayStatesAsync(Tenant, D(0), D(19), Ct)).Count);
        Assert.Equal(2, (await world.Rollups.ListRowsAsync(Tenant, [D(1)], Ct)).Count);
    }

    [Fact]
    public async Task NothingNewerThanRawDaysIsEverDeleted()
    {
        var world = await ReadyWorldAsync();
        world.Options.RetentionRawDays = 58; // newest purgeable day is day 1; day 2 is kept

        var result = await world.Service().RunTenantAsync(Tenant, Ct);

        Assert.Equal(2, result.DaysPurged);
        Assert.Equal(2, await world.LedgerCountAsync()); // day 2 and day 25 remain
        Assert.Equal(D(2), (await world.Rollups.GetTenantStateAsync(Tenant, Ct)).RawPurgedBefore);
    }

    [Fact]
    public async Task ADirtyRollupStopsThePass_AndNoLaterDayIsDeleted()
    {
        var world = await ReadyWorldAsync();
        await world.Rollups.MarkDirtyAsync(Tenant, [D(1)], Ct);

        var result = await world.Service().RunTenantAsync(Tenant, Ct);

        Assert.Equal(1, result.DaysPurged);
        Assert.Equal(D(1), result.BlockedDay);
        Assert.Contains("dirty", result.BlockedReason);
        Assert.Equal(4, await world.LedgerCountAsync());
        Assert.Equal(D(1), (await world.Rollups.GetTenantStateAsync(Tenant, Ct)).RawPurgedBefore);
    }

    [Fact]
    public async Task ALateRowAfterTheRollupBlocksTheDay()
    {
        var world = await ReadyWorldAsync();
        await world.LedgerRowAsync(0, hour: 9); // written after the day was rolled and exported

        var result = await world.Service().RunTenantAsync(Tenant, Ct);

        Assert.Equal(0, result.DaysPurged);
        Assert.Equal(D(0), result.BlockedDay);
        Assert.Contains("late row", result.BlockedReason);
        Assert.Equal(6, await world.LedgerCountAsync());
        Assert.Null((await world.Rollups.GetTenantStateAsync(Tenant, Ct)).RawPurgedBefore);
    }

    [Fact]
    public async Task ADayWhoseRowsAreNotExportedYetIsKept_AndAnExportWithAnotherRowCountDoesNotCount()
    {
        var world = await ReadyWorldAsync();
        await world.Export.InvalidateDaysAsync(Tenant, [D(1)], Ct); // a repricing deletes the export state of the day

        var missing = await world.Service().RunTenantAsync(Tenant, Ct);

        Assert.Equal((1, D(1)), (missing.DaysPurged, missing.BlockedDay));
        Assert.Contains("not exported", missing.BlockedReason);

        await world.ExportAsync(1, UsageExportDataset.Ledger, 1); // exported when the day had one row less
        await world.ExportAsync(1, UsageExportDataset.Generation, 1);
        var stale = await world.Service().RunTenantAsync(Tenant, Ct);

        Assert.Equal((0, D(1)), (stale.DaysPurged, stale.BlockedDay));
        Assert.Contains("has 1 rows but the store has 2", stale.BlockedReason);
        Assert.Equal(4, await world.LedgerCountAsync());
    }

    [Fact]
    public async Task ADayWithNoRowsNeedsNoExport_ButItNeedsItsRollup()
    {
        var world = await ReadyWorldAsync();
        var builder = new UsageRollupBuilder(world.Ledger, world.Generation, world.Sessions, world.Clock);
        // A gap: remove the rollup of day 5 (an empty day) by listing days around it and rebuilding the others only.
        var fresh = new InMemoryUsageRollupStore();
        foreach (var day in Enumerable.Range(0, 20).Where(day => day != 5)) await fresh.ReplaceDayAsync(await builder.BuildDayAsync(Tenant, D(day), Ct), Ct);
        var service = new UsageRetentionService(fresh, world.Ledger, world.Generation, world.Export, world.Options, world.Clock);

        var result = await service.RunTenantAsync(Tenant, Ct);

        Assert.Equal(5, result.DaysPurged); // days 0 to 4, all of them
        Assert.Equal(D(5), result.BlockedDay);
        Assert.Contains("no rollup", result.BlockedReason);
        Assert.Equal(1, await world.LedgerCountAsync());
    }

    [Fact]
    public async Task ARunStartsAtTheOldestDayWithRows_NotAtTheOldestRolledDay()
    {
        // Catching up rolls newest first, so day 0 may have no rollup while day 1 and later have. The pass must not skip day 0.
        var world = await ReadyWorldAsync();
        var builder = new UsageRollupBuilder(world.Ledger, world.Generation, world.Sessions, world.Clock);
        var fresh = new InMemoryUsageRollupStore();
        foreach (var day in Enumerable.Range(1, 19)) await fresh.ReplaceDayAsync(await builder.BuildDayAsync(Tenant, D(day), Ct), Ct);
        var service = new UsageRetentionService(fresh, world.Ledger, world.Generation, world.Export, world.Options, world.Clock);

        var result = await service.RunTenantAsync(Tenant, Ct);

        Assert.Equal((0, D(0)), (result.DaysPurged, result.BlockedDay));
        Assert.Equal(5, await world.LedgerCountAsync());
        Assert.Null((await fresh.GetTenantStateAsync(Tenant, Ct)).RawPurgedBefore);
    }

    [Fact]
    public async Task ASecondPassContinuesAtTheWatermark_AndRemovesBatchesUntilTheDayIsEmpty()
    {
        var world = new World();
        world.Options.RetentionBatchSize = 2;
        for (var index = 0; index < 5; index++) await world.LedgerRowAsync(0, hour: index);
        await world.RollAsync(0, 19);
        await world.ExportAsync(0, UsageExportDataset.Ledger, 5);

        var first = await world.Service().RunTenantAsync(Tenant, Ct);
        var second = await world.Service().RunTenantAsync(Tenant, Ct);

        Assert.Equal((20, 5), (first.DaysPurged, first.RowsDeleted));
        Assert.Equal((0, 0), (second.DaysPurged, (int)second.RowsDeleted));
        Assert.Equal(0, await world.LedgerCountAsync());
    }

    [Fact]
    public async Task WithoutTheExportStoreOrWithRawDaysZeroTheServiceDeletesNothing()
    {
        var world = await ReadyWorldAsync();

        var noExport = world.Service(withExport: false);
        Assert.False(noExport.IsActive);
        Assert.Equal(0, (await noExport.RunTenantAsync(Tenant, Ct)).DaysPurged);

        world.Options.RetentionRawDays = 0;
        Assert.False(world.Service().IsActive);
        Assert.Equal(0, (await world.Service().RunTenantAsync(Tenant, Ct)).DaysPurged);
        Assert.Equal(5, await world.LedgerCountAsync());
    }

    [Fact]
    public async Task TheRollupJobRunsTheRetentionAfterItsPass()
    {
        var world = new World();
        world.Options.MaxDaysPerPass = 400; // a first pass rolls newest first, so let it reach day 0
        var tenants = new InMemoryTenantStore();
        await tenants.CreateAsync(new Tenant(Tenant, "T1", TenantStatus.Active, true, Day0, Day0), Ct);
        await world.LedgerRowAsync(0);
        await world.ExportAsync(0, UsageExportDataset.Ledger, 1);
        var builder = new UsageRollupBuilder(world.Ledger, world.Generation, world.Sessions, world.Clock);
        var job = new UsageRollupService(
            tenants, world.Rollups, builder, world.Options, world.Ledger, world.Generation, null, world.Clock, null, world.Service());

        var result = await job.RunPassAsync(Ct);

        Assert.Equal(0, result.Failures);
        Assert.Equal(0, await world.LedgerCountAsync());
        var state = await world.Rollups.GetTenantStateAsync(Tenant, Ct);
        Assert.NotNull(state.LastPassAt);
        Assert.Equal(D(20), state.RawPurgedBefore);
        // The day that was purged keeps its rollup rows.
        Assert.Single(await world.Rollups.ListRowsAsync(Tenant, [D(0)], Ct));
    }

    [Fact]
    public async Task AFailingRetentionDoesNotFailTheRollupPassItself()
    {
        var world = new World();
        world.Options.MaxDaysPerPass = 400; // a first pass rolls newest first, so let it reach day 0
        var tenants = new InMemoryTenantStore();
        await tenants.CreateAsync(new Tenant(Tenant, "T1", TenantStatus.Active, true, Day0, Day0), Ct);
        await world.LedgerRowAsync(0);
        await world.ExportAsync(0, UsageExportDataset.Ledger, 1);
        var builder = new UsageRollupBuilder(world.Ledger, world.Generation, world.Sessions, world.Clock);
        var retention = new UsageRetentionService(world.Rollups, new FailingDeleteLedger(world.Ledger), world.Generation, world.Export, world.Options, world.Clock);
        var job = new UsageRollupService(
            tenants, world.Rollups, builder, world.Options, world.Ledger, world.Generation, null, world.Clock, null, retention);

        var result = await job.RunPassAsync(Ct);

        Assert.Equal(1, result.Failures);
        Assert.Equal(20, (await world.Rollups.ListDayStatesAsync(Tenant, D(0), D(19), Ct)).Count);
        Assert.Equal(1, await world.LedgerCountAsync());
    }

    [Fact]
    public async Task ALateRowThatLandsBetweenTheRecountAndTheDelete_IsReportedAsDeletedUnseen()
    {
        var world = await ReadyWorldAsync();
        var racing = new RacingLedger(world.Ledger, () => world.LedgerRowAsync(0, hour: 9)) { InsertOnDelete = true };
        var service = new UsageRetentionService(world.Rollups, racing, world.Generation, world.Export, world.Options, world.Clock);

        var result = await service.RunTenantAsync(Tenant, Ct);

        Assert.Equal(1, result.UnseenRowsDeleted);
    }

    [Fact]
    public async Task ALateRowThatLandsAfterTheCheckButBeforeTheDelete_BlocksTheDayInstead()
    {
        var world = await ReadyWorldAsync();
        var racing = new RacingLedger(world.Ledger, () => world.LedgerRowAsync(0, hour: 9)) { InsertAfterFirstCount = true };
        var service = new UsageRetentionService(world.Rollups, racing, world.Generation, world.Export, world.Options, world.Clock);

        var result = await service.RunTenantAsync(Tenant, Ct);

        Assert.Equal(0, result.DaysPurged);
        Assert.Equal(D(0), result.BlockedDay);
        Assert.Contains("late row", result.BlockedReason);
        Assert.Equal(0, result.UnseenRowsDeleted);
        Assert.Equal(6, await world.LedgerCountAsync());
    }

    /// <summary>A late row marks its day dirty. After the purge the rollup is the only record of the day, so the readers keep reading it.</summary>
    [Fact]
    public async Task ALateRowOnAPurgedDay_DoesNotHideTheDayFromReportsAndBudgets()
    {
        var world = await ReadyWorldAsync();
        await world.Service().RunTenantAsync(Tenant, Ct);
        await world.LedgerRowAsync(1, hour: 9);
        await world.Rollups.MarkDirtyAsync(Tenant, [D(1)], Ct); // what the ledger writer does after a late row

        var reports = new UsageAnalyticsService(world.Sessions, world.Ledger, world.Generation, world.Rollups, world.Options);
        var report = await reports.GetReportAsync(Tenant, Day0, Day0.AddDays(3).AddTicks(-1), Ct);

        // Days 0 to 2: four ledger rows of 0.1 and one generation row of 0.1.
        Assert.Equal(0.5m, report.TotalCost);

        var budgets = new InMemoryBudgetStore();
        await budgets.UpsertAsync(
            new LariBudget(Guid.NewGuid(), Tenant, LimitType: BudgetLimitType.Currency, Limit: 100m, Currency: "USD", Period: BudgetPeriod.Lifetime), Ct);
        var service = new BudgetService(
            budgets, world.Ledger, world.Generation, usageCacheTtl: TimeSpan.Zero, clock: world.Clock,
            rollupStore: world.Rollups, analyticsOptions: world.Options);

        // The same five rows plus the ledger row of day 25, still raw.
        Assert.Equal(0.6m, Assert.Single(await service.GetStatusesAsync(Tenant, Ct)).CurrentUsage);
    }

    [Fact]
    public async Task ARowWrittenWhileTheDayIsDeleted_IsKept_WhenTheStoreDeletesById()
    {
        var world = await ReadyWorldAsync();
        var racing = new IdRacingLedger(world.Ledger) { OnDelete = () => world.LedgerRowAsync(0, hour: 9) };
        var service = new UsageRetentionService(world.Rollups, racing, world.Generation, world.Export, world.Options, world.Clock);

        var result = await service.RunTenantAsync(Tenant, Ct);

        Assert.Equal((20, 5L, 0L), (result.DaysPurged, result.RowsDeleted, result.UnseenRowsDeleted));
        Assert.Equal(2, await world.LedgerCountAsync()); // the late row and day 25
    }

    [Fact]
    public async Task ARowWrittenBeforeTheRowsOfTheDayAreListed_BlocksTheDay_WhenTheStoreDeletesById()
    {
        var world = await ReadyWorldAsync();
        var racing = new IdRacingLedger(world.Ledger) { OnList = () => world.LedgerRowAsync(0, hour: 9) };
        var service = new UsageRetentionService(world.Rollups, racing, world.Generation, world.Export, world.Options, world.Clock);

        var result = await service.RunTenantAsync(Tenant, Ct);

        Assert.Equal((0, D(0)), (result.DaysPurged, result.BlockedDay));
        Assert.Contains("late row", result.BlockedReason);
        Assert.Equal(6, await world.LedgerCountAsync());
    }

    /// <summary>A store that deletes by id, with a late row written just before it lists the rows of a day or just before it deletes.</summary>
    private sealed class IdRacingLedger(InMemoryEmbeddingUsageStore inner) : IEmbeddingUsageStore
    {
        public Func<Task>? OnList { get; set; }
        public Func<Task>? OnDelete { get; set; }

        public bool SupportsDeleteByIds => true;

        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default) => inner.RecordAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null, DateTimeOffset? until = null, int limit = 5000,
            CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);

        public async ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListPageAsync(
            string tenantId, DateTimeOffset? since, DateTimeOffset? until, UsagePageCursor? after, int pageSize, CancellationToken cancellationToken = default)
        {
            if (OnList is { } write)
            {
                OnList = null;
                await write();
            }

            return await inner.ListPageAsync(tenantId, since, until, after, pageSize, cancellationToken);
        }

        public ValueTask<IReadOnlyList<UsageDayCount>> CountByDayAsync(
            string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, CancellationToken cancellationToken = default)
            => inner.CountByDayAsync(tenantId, since, untilExclusive, cancellationToken);

        public ValueTask<UsageLedgerBounds?> GetBoundsAsync(string tenantId, CancellationToken cancellationToken = default)
            => inner.GetBoundsAsync(tenantId, cancellationToken);

        public async ValueTask<int> DeleteBeforeAsync(string tenantId, DateTimeOffset before, int limit, CancellationToken cancellationToken = default)
        {
            await RaceAsync();
            return await inner.DeleteBeforeAsync(tenantId, before, limit, cancellationToken);
        }

        public async ValueTask<int> DeleteByIdsAsync(string tenantId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
        {
            await RaceAsync();
            return await inner.DeleteByIdsAsync(tenantId, ids, cancellationToken);
        }

        private async Task RaceAsync()
        {
            if (OnDelete is { } write)
            {
                OnDelete = null;
                await write();
            }
        }
    }

    private sealed class RacingLedger(InMemoryEmbeddingUsageStore inner, Func<Task> lateWrite) : IEmbeddingUsageStore
    {
        private int _counts;
        public bool InsertOnDelete { get; set; }
        public bool InsertAfterFirstCount { get; init; }

        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default) => inner.RecordAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null, DateTimeOffset? until = null, int limit = 5000,
            CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);

        public async ValueTask<IReadOnlyList<UsageDayCount>> CountByDayAsync(
            string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, CancellationToken cancellationToken = default)
        {
            var counts = await inner.CountByDayAsync(tenantId, since, untilExclusive, cancellationToken);
            if (InsertAfterFirstCount && _counts++ == 0)
            {
                await lateWrite();
            }

            return counts;
        }

        public ValueTask<UsageLedgerBounds?> GetBoundsAsync(string tenantId, CancellationToken cancellationToken = default)
            => inner.GetBoundsAsync(tenantId, cancellationToken);

        public async ValueTask<int> DeleteBeforeAsync(string tenantId, DateTimeOffset before, int limit, CancellationToken cancellationToken = default)
        {
            if (InsertOnDelete)
            {
                InsertOnDelete = false;
                await lateWrite();
            }

            return await inner.DeleteBeforeAsync(tenantId, before, limit, cancellationToken);
        }
    }

    private sealed class FailingDeleteLedger(InMemoryEmbeddingUsageStore inner) : IEmbeddingUsageStore
    {
        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default) => inner.RecordAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null, DateTimeOffset? until = null, int limit = 5000,
            CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);

        public ValueTask<IReadOnlyList<UsageDayCount>> CountByDayAsync(
            string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, CancellationToken cancellationToken = default)
            => inner.CountByDayAsync(tenantId, since, untilExclusive, cancellationToken);

        public ValueTask<UsageLedgerBounds?> GetBoundsAsync(string tenantId, CancellationToken cancellationToken = default)
            => inner.GetBoundsAsync(tenantId, cancellationToken);

        public ValueTask<int> DeleteBeforeAsync(string tenantId, DateTimeOffset before, int limit, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("the store is down");
    }

    // ---- options ----

    private static UsageAnalyticsOptions Options(Action<UsageAnalyticsOptions>? change = null)
    {
        var options = new UsageAnalyticsOptions { RollupsEnabled = true, RetentionRawDays = 90, RetentionExportAvailable = true };
        change?.Invoke(options);
        return options;
    }

    [Fact]
    public void TheDefaultIsOff_AndAValidSetupPasses()
    {
        Assert.Equal(0, new UsageAnalyticsOptions().Validate().RetentionRawDays);
        Assert.Equal(5000, new UsageAnalyticsOptions().RetentionBatchSize);
        Options().Validate();
        Options(o => o.RetentionRawDays = 31).Validate(); // VerifyDays + 1
    }

    [Fact]
    public void RawDaysBelowTheVerificationWindowOrAboveTheLimitIsRefusedWithTheKeyAndTheLeastValue()
    {
        var below = Assert.Throws<InvalidOperationException>(() => Options(o => o.RetentionRawDays = 30).Validate());
        Assert.Contains("Retention:RawDays", below.Message);
        Assert.Contains("between 31 and 36500", below.Message);

        var wide = Assert.Throws<InvalidOperationException>(() => Options(o => { o.VerifyDays = 10; o.RecomputeDays = 30; o.GraceMinutes = 1440; o.RetentionRawDays = 20; }).Validate());
        Assert.Contains("between 32 and 36500", wide.Message); // RecomputeDays 30 + 1 grace day + 1

        Assert.Throws<InvalidOperationException>(() => Options(o => o.RetentionRawDays = 36_501).Validate());
    }

    [Fact]
    public void BatchSizeIsBoundedFrom100To50000()
    {
        Assert.Contains("Retention:BatchSize", Assert.Throws<InvalidOperationException>(() => Options(o => o.RetentionBatchSize = 99).Validate()).Message);
        Assert.Contains("Retention:BatchSize", Assert.Throws<InvalidOperationException>(() => Options(o => o.RetentionBatchSize = 50_001).Validate()).Message);
        Options(o => o.RetentionBatchSize = 100).Validate();
        Options(o => o.RetentionBatchSize = 50_000).Validate();
    }

    [Fact]
    public void RetentionNeedsTheRollupsAndTheExport()
    {
        var noRollups = Assert.Throws<InvalidOperationException>(() => Options(o => o.RollupsEnabled = false).Validate());
        Assert.Contains("needs the daily rollups", noRollups.Message);

        var noExport = Assert.Throws<InvalidOperationException>(() => Options(o => o.RetentionExportAvailable = false).Validate());
        Assert.Contains("raw-row retention needs the usage export", noExport.Message);
    }

    private static IConfiguration Config(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value))).Build();

    [Fact]
    public void ConfigurationReadsTheKeys_AndTheExportMustCoverTheLedgerAndTheGenerationRows()
    {
        var ok = UsageAnalyticsOptions.FromConfiguration(Config(
            ("Billing:Analytics:Rollups:Enabled", "true"), ("Billing:Analytics:Retention:RawDays", "45"), ("Billing:Analytics:Retention:BatchSize", "250"),
            ("Billing:Export:Enabled", "true")));
        Assert.Equal((45, 250, true), (ok.RetentionRawDays, ok.RetentionBatchSize, ok.RetentionExportAvailable));

        var listed = UsageAnalyticsOptions.FromConfiguration(Config(
            ("Billing:Analytics:Rollups:Enabled", "true"), ("Billing:Analytics:Retention:RawDays", "45"),
            ("Billing:Export:Enabled", "true"), ("Billing:Export:Datasets", "Generation, ledger")));
        Assert.True(listed.RetentionExportAvailable);

        foreach (var datasets in new[] { "ledger,rollup", "generation", "rollup" })
        {
            var failure = Assert.Throws<InvalidOperationException>(() => UsageAnalyticsOptions.FromConfiguration(Config(
                ("Billing:Analytics:Rollups:Enabled", "true"), ("Billing:Analytics:Retention:RawDays", "45"),
                ("Billing:Export:Enabled", "true"), ("Billing:Export:Datasets", datasets))));
            Assert.Contains("raw-row retention needs the usage export", failure.Message);
        }

        Assert.Throws<InvalidOperationException>(() => UsageAnalyticsOptions.FromConfiguration(Config(
            ("Billing:Analytics:Rollups:Enabled", "true"), ("Billing:Analytics:Retention:RawDays", "45"), ("Billing:Export:Enabled", "false"))));
        Assert.Equal(0, UsageAnalyticsOptions.FromConfiguration(Config()).RetentionRawDays);
    }

    [Fact]
    public async Task TheStatusReportsTheConfiguredRetention()
    {
        var rollups = new InMemoryUsageRollupStore();
        var status = await new UsageRollupAdminService(rollups, Options(o => o.RetentionRawDays = 60)).GetStatusAsync(Tenant, Ct);
        Assert.Equal(60, status.RetentionRawDays);
        Assert.Equal(60, (await new UsageRollupAdminService(null, Options(o => o.RetentionRawDays = 60)).GetStatusAsync(Tenant, Ct)).RetentionRawDays);
    }
}
