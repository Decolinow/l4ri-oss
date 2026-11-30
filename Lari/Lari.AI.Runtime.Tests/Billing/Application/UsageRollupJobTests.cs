using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// The daily rollup job with a fake clock and a fake lock: closed days newest first, idempotence, late rows found by the verification,
/// dirty days rolled again, a restart that resumes, the purge watermark, the lease, and a failing day that never blocks the others.
/// </summary>
public sealed class UsageRollupJobTests
{
    private const string Tenant = "t1";
    private static readonly DateTimeOffset Day0 = new(2026, 5, 1, 0, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Locks : IDistributedLockService
    {
        public bool Busy { get; set; }

        public List<string> Keys { get; } = [];

        public int Released { get; private set; }

        public Task<IDistributedLockHandle?> AcquireLockAsync(string resourceKey, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
        {
            Keys.Add(resourceKey);
            return Task.FromResult<IDistributedLockHandle?>(Busy ? null : new Handle(resourceKey, this));
        }

        private sealed class Handle(string key, Locks owner) : IDistributedLockHandle
        {
            public string ResourceKey => key;

            public string OwnerToken => "owner";

            public TimeSpan Expiry => TimeSpan.FromMinutes(10);

            public Task<bool> RenewAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public Task ReleaseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public void Dispose() => owner.Released++;

            public ValueTask DisposeAsync()
            {
                owner.Released++;
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class World
    {
        public InMemoryEmbeddingUsageStore Ledger { get; } = new();
        public InMemoryGenerationUsageStore Generation { get; } = new();
        public InMemoryChatStore Sessions { get; } = new();
        public InMemoryUsageRollupStore Rollups { get; } = new();
        public InMemoryTenantStore Tenants { get; } = new();
        public Clock Clock { get; } = new(Day0.AddDays(10).AddHours(2));
        public Locks Locks { get; } = new();
        public UsageAnalyticsOptions Options { get; } = new() { RollupsEnabled = true };

        public UsageRollupService Service(IEmbeddingUsageStore? ledger = null, Locks? locks = null)
            => new(
                Tenants, Rollups, new UsageRollupBuilder(ledger ?? Ledger, Generation, Sessions, Clock), Options, ledger ?? Ledger, Generation,
                locks ?? Locks, Clock);

        public async Task AddTenantAsync() => await Tenants.CreateAsync(new Tenant(Tenant, "T1", TenantStatus.Active, true, Day0, Day0), Ct);

        public async Task RowAsync(DateTimeOffset at, int tokens = 10)
            => await Ledger.RecordAsync(new EmbeddingUsageRecord(
                Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, tokens, UserId: "u", Cost: 0.1m, Currency: "USD", Timestamp: at), Ct);

        public async Task<IReadOnlyList<DateOnly>> RolledDaysAsync()
            => (await Rollups.ListDayStatesAsync(Tenant, DateOnly.MinValue, DateOnly.MaxValue, Ct)).Select(state => state.Day).ToArray();
    }

    private static DateOnly D(int offset) => DateOnly.FromDateTime(Day0.AddDays(offset).UtcDateTime);

    private static async Task<World> WorldWithRowsAsync(params int[] dayOffsets)
    {
        var world = new World();
        await world.AddTenantAsync();
        foreach (var offset in dayOffsets) await world.RowAsync(Day0.AddDays(offset).AddHours(5));
        return world;
    }

    [Fact]
    public async Task TheFirstPassRollsTheClosedDaysNewestFirstFromTheOldestRowAndNeverTheOpenOnes()
    {
        // now is day 10 at 02:00 with the default grace of 60 minutes: day 9 closed at 01:00, day 10 is open.
        var world = await WorldWithRowsAsync(0, 3, 9, 10);

        var result = await world.Service().RunPassAsync(Ct);

        Assert.Equal(1, result.Tenants);
        Assert.Equal(0, result.Failures);
        var days = await world.RolledDaysAsync();
        Assert.Equal(Enumerable.Range(0, 10).Select(D), days);
        Assert.DoesNotContain(D(10), days);
        // An empty day is a rolled day: it has a state and no rows.
        Assert.Empty(await world.Rollups.ListRowsAsync(Tenant, [D(1)], Ct));
        Assert.Contains(D(1), days);
        var state = await world.Rollups.GetTenantStateAsync(Tenant, Ct);
        Assert.Equal(world.Clock.Now, state.LastPassAt);
        Assert.Equal(world.Clock.Now, state.LastVerificationAt);
    }

    [Fact]
    public async Task TheGraceWindowKeepsADayOpen()
    {
        var world = await WorldWithRowsAsync(8, 9);
        world.Clock.Now = Day0.AddDays(10).AddMinutes(30); // day 9 ended 30 minutes ago, the grace is 60

        await world.Service().RunPassAsync(Ct);

        var days = await world.RolledDaysAsync();
        Assert.Contains(D(8), days);
        Assert.DoesNotContain(D(9), days);
    }

    [Fact]
    public async Task APassRollsAtMostMaxDaysPerPassOfTheBacklogAndTheNextPassContinuesOlder()
    {
        var world = await WorldWithRowsAsync(0, 9);
        world.Options.MaxDaysPerPass = 3;
        world.Options.RecomputeDays = 0;
        world.Options.VerifyDays = 1; // the verification also rolls a day that has rows and no rollup, so keep it to the newest day

        await world.Service().RunPassAsync(Ct);
        Assert.Equal([D(7), D(8), D(9)], await world.RolledDaysAsync());

        await world.Service().RunPassAsync(Ct);
        Assert.Equal([D(4), D(5), D(6), D(7), D(8), D(9)], await world.RolledDaysAsync());

        for (var i = 0; i < 3; i++) await world.Service().RunPassAsync(Ct);
        Assert.Equal(Enumerable.Range(0, 10).Select(D), await world.RolledDaysAsync());
    }

    [Fact]
    public async Task TwoPassesAndTwoInstancesStoreIdenticalRows()
    {
        var world = await WorldWithRowsAsync(0, 2, 5, 9);
        await world.Service().RunPassAsync(Ct);
        var first = await world.Rollups.ListRowsAsync(Tenant, Enumerable.Range(0, 10).Select(D).ToArray(), Ct);

        world.Clock.Now = world.Clock.Now.AddMinutes(15);
        await world.Service().RunPassAsync(Ct);
        await world.Service().RunPassAsync(Ct);
        var second = await world.Rollups.ListRowsAsync(Tenant, Enumerable.Range(0, 10).Select(D).ToArray(), Ct);

        Assert.Equal(first, second);
    }

    [Fact]
    public async Task ALateRowInsideAClosedDayIsFoundByTheVerificationPassAndNotBeforeItIsDue()
    {
        var world = await WorldWithRowsAsync(0, 4);
        world.Options.RecomputeDays = 1;
        await world.Service().RunPassAsync(Ct);
        // A row for day 4, written after an outage (stamped at the call, stored later).
        await world.RowAsync(Day0.AddDays(4).AddHours(9), tokens: 777);

        world.Clock.Now = world.Clock.Now.AddHours(1); // verification is every 6 hours: not due yet
        await world.Service().RunPassAsync(Ct);
        Assert.Equal(10, (await world.Rollups.ListRowsAsync(Tenant, [D(4)], Ct)).Sum(row => row.Measures.Tokens));

        world.Clock.Now = world.Clock.Now.AddHours(6);
        await world.Service().RunPassAsync(Ct);

        Assert.Equal(787, (await world.Rollups.ListRowsAsync(Tenant, [D(4)], Ct)).Sum(row => row.Measures.Tokens));
        Assert.Equal(2, Assert.Single(await world.Rollups.ListDayStatesAsync(Tenant, D(4), D(4), Ct)).LedgerRows);
    }

    [Fact]
    public async Task ADirtyDayIsRolledAgain()
    {
        var world = await WorldWithRowsAsync(0, 4);
        world.Options.RecomputeDays = 0;
        await world.Service().RunPassAsync(Ct);
        await world.RowAsync(Day0.AddDays(2).AddHours(1), tokens: 55);
        await world.Rollups.MarkDirtyAsync(Tenant, [D(2)], Ct);
        Assert.False(Assert.Single(await world.Rollups.ListDayStatesAsync(Tenant, D(2), D(2), Ct)).IsClean);

        world.Clock.Now = world.Clock.Now.AddMinutes(15);
        await world.Service().RunPassAsync(Ct);

        var state = Assert.Single(await world.Rollups.ListDayStatesAsync(Tenant, D(2), D(2), Ct));
        Assert.True(state.IsClean);
        Assert.Equal(55, (await world.Rollups.ListRowsAsync(Tenant, [D(2)], Ct)).Sum(row => row.Measures.Tokens));
    }

    [Fact]
    public async Task ARestartHalfwayResumesWhereThePreviousInstanceStopped()
    {
        var world = await WorldWithRowsAsync(0, 9);
        world.Options.MaxDaysPerPass = 4;
        world.Options.RecomputeDays = 0;
        world.Options.VerifyDays = 1;
        await world.Service().RunPassAsync(Ct);
        var afterFirst = await world.RolledDaysAsync();

        // A fresh service object (a restart) continues from the stored days; it does not start over.
        var restarted = world.Service();
        await restarted.RunPassAsync(Ct);

        Assert.Equal([D(6), D(7), D(8), D(9)], afterFirst);
        Assert.Equal(Enumerable.Range(2, 8).Select(D), await world.RolledDaysAsync());
    }

    [Fact]
    public async Task ADayBeforeRawPurgedBeforeIsSkipped()
    {
        var world = await WorldWithRowsAsync(0, 6, 9);
        await world.Rollups.SaveTenantStateAsync(new UsageRollupTenantState(Tenant, null, null, D(5), default), Ct);

        await world.Service().RunPassAsync(Ct);

        var days = await world.RolledDaysAsync();
        Assert.All(days, day => Assert.True(day >= D(5)));
        Assert.Contains(D(6), days);
        Assert.Equal(D(5), (await world.Rollups.GetTenantStateAsync(Tenant, Ct)).RawPurgedBefore);
    }

    [Fact]
    public async Task TheLeaseIsPerTenant_ABusyLeaseSkipsTheTenant_AndTheHandleIsAlwaysReleased()
    {
        var world = await WorldWithRowsAsync(0, 9);
        world.Locks.Busy = true;
        var skipped = await world.Service().RunPassAsync(Ct);
        Assert.Equal(0, skipped.Tenants);
        Assert.Empty(await world.RolledDaysAsync());
        Assert.Equal($"usage-rollup:{Tenant}", Assert.Single(world.Locks.Keys));

        world.Locks.Busy = false;
        var ran = await world.Service().RunPassAsync(Ct);
        Assert.Equal(1, ran.Tenants);
        Assert.Equal(1, world.Locks.Released);
    }

    [Fact]
    public async Task AFailingDayIsCountedAndRetriedAndNeverBlocksTheOthers()
    {
        var world = await WorldWithRowsAsync(0, 5, 9);
        world.Options.RecomputeDays = 0;
        var failing = new FailingOnce(world.Ledger, D(5));

        var first = await world.Service(failing).RunPassAsync(Ct);

        Assert.Equal(1, first.Failures);
        var days = await world.RolledDaysAsync();
        Assert.DoesNotContain(D(5), days);
        Assert.Contains(D(9), days);
        Assert.Contains(D(0), days);
        Assert.NotNull((await world.Rollups.GetTenantStateAsync(Tenant, Ct)).LastPassAt);

        world.Clock.Now = world.Clock.Now.AddMinutes(15);
        var second = await world.Service(failing).RunPassAsync(Ct);

        Assert.Equal(0, second.Failures);
        Assert.Contains(D(5), await world.RolledDaysAsync());
    }

    [Fact]
    public async Task ATenantWithNoRowsRollsNothing_AndADeletedTenantIsNotVisited()
    {
        var world = new World();
        await world.AddTenantAsync();
        await world.Tenants.CreateAsync(new Tenant("gone", "Gone", TenantStatus.Deleted, false, Day0, Day0), Ct);

        var result = await world.Service().RunPassAsync(Ct);

        Assert.Equal(1, result.Tenants);
        Assert.Empty(await world.RolledDaysAsync());
    }

    [Fact]
    public async Task WithRollupsDisabledTheServiceDoesNothing()
    {
        var world = await WorldWithRowsAsync(0, 9);
        world.Options.RollupsEnabled = false;
        var service = world.Service();

        await service.StartAsync(Ct);
        await service.StopAsync(Ct);

        Assert.Empty(await world.RolledDaysAsync());
    }

    [Fact]
    public void TheOptionsHaveTheDocumentedDefaults_AndOutOfRangeValuesNameTheirKey()
    {
        var defaults = UsageAnalyticsOptions.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.Equal((5_000_000L, false, 60, 2, 30, 6, 30, 15), (
            defaults.MaxLedgerRows, defaults.RollupsEnabled, defaults.GraceMinutes, defaults.RecomputeDays, defaults.VerifyDays,
            defaults.VerifyIntervalHours, defaults.MaxDaysPerPass, defaults.PassIntervalMinutes));

        foreach (var (key, value, message) in new[]
        {
            ("MaxLedgerRows", "0", "Billing:Analytics:MaxLedgerRows"),
            ("Rollups:GraceMinutes", "1441", "Billing:Analytics:Rollups:GraceMinutes must be between 0 and 1440"),
            ("Rollups:RecomputeDays", "31", "Billing:Analytics:Rollups:RecomputeDays must be between 0 and 30"),
            ("Rollups:VerifyDays", "0", "Billing:Analytics:Rollups:VerifyDays must be between 1 and 90"),
            ("Rollups:VerifyIntervalHours", "169", "Billing:Analytics:Rollups:VerifyIntervalHours must be between 1 and 168"),
            ("Rollups:MaxDaysPerPass", "401", "Billing:Analytics:Rollups:MaxDaysPerPass must be between 1 and 400"),
            ("Rollups:PassIntervalMinutes", "0", "Billing:Analytics:Rollups:PassIntervalMinutes must be between 1 and 1440"),
            ("Rollups:Enabled", "maybe", "Billing:Analytics:Rollups:Enabled must be true or false"),
            ("MaxLedgerRows", "many", "Billing:Analytics:MaxLedgerRows must be a whole number")
        })
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [$"Billing:Analytics:{key}"] = value }).Build();
            var error = Assert.Throws<InvalidOperationException>(() => UsageAnalyticsOptions.FromConfiguration(configuration));
            Assert.Contains(message, error.Message);
        }

        var valid = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Billing:Analytics:Rollups:Enabled"] = "true", ["Billing:Analytics:Rollups:GraceMinutes"] = "0", ["Billing:Analytics:MaxLedgerRows"] = "10"
        }).Build();
        var options = UsageAnalyticsOptions.FromConfiguration(valid);
        Assert.True(options.RollupsEnabled);
        Assert.Equal((0, 10L), (options.GraceMinutes, options.MaxLedgerRows));
    }

    /// <summary>A ledger whose aggregation of one day throws the first time it is asked, like a store that hiccups.</summary>
    private sealed class FailingOnce(InMemoryEmbeddingUsageStore inner, DateOnly day) : IEmbeddingUsageStore
    {
        private bool _failed;

        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default) => inner.RecordAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null, DateTimeOffset? until = null,
            int limit = 5000, CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListPageAsync(
            string tenantId, DateTimeOffset? since, DateTimeOffset? until, UsagePageCursor? after, int pageSize, CancellationToken cancellationToken = default)
            => inner.ListPageAsync(tenantId, since, until, after, pageSize, cancellationToken);

        public ValueTask<UsageAggregateResult> AggregateAsync(
            string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, long maxRows = 5_000_000, CancellationToken cancellationToken = default)
        {
            if (!_failed && UsageRollupFold.DayOf(since) == day && untilExclusive - since == TimeSpan.FromDays(1))
            {
                _failed = true;
                throw new IOException("the store is down");
            }

            return inner.AggregateAsync(tenantId, since, untilExclusive, maxRows, cancellationToken);
        }

        public ValueTask<IReadOnlyList<UsageDayCount>> CountByDayAsync(
            string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, CancellationToken cancellationToken = default)
            => inner.CountByDayAsync(tenantId, since, untilExclusive, cancellationToken);

        public ValueTask<UsageLedgerBounds?> GetBoundsAsync(string tenantId, CancellationToken cancellationToken = default)
            => inner.GetBoundsAsync(tenantId, cancellationToken);
    }
}
