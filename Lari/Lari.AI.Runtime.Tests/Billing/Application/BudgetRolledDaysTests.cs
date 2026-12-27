using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// With rollups on, a budget reads the clean rolled days of its period from the rollup store and only the tail from the stores' sums:
/// the answer equals the all-raw sum, a dirty day is read raw, and today is live.
/// </summary>
public sealed class BudgetRolledDaysTests
{
    private const string Tenant = "t1";
    private static readonly DateTimeOffset Now = new(2026, 3, 20, 15, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class World
    {
        public InMemoryEmbeddingUsageStore Ledger { get; } = new();
        public InMemoryGenerationUsageStore Generation { get; } = new();
        public InMemoryUsageRollupStore Rollups { get; } = new();
        public InMemoryBudgetStore Budgets { get; } = new();

        public TimeSpan Ttl { get; set; } = TimeSpan.Zero;

        public BudgetService Service(bool rollups, DateTimeOffset? now = null)
            => new(
                Budgets, Ledger, Generation, usageCacheTtl: Ttl, clock: new FixedClock(now ?? Now),
                rollupStore: Rollups, analyticsOptions: new UsageAnalyticsOptions { RollupsEnabled = rollups });

        public async Task RollAsync(params DateOnly[] days)
        {
            var builder = new UsageRollupBuilder(Ledger, Generation, new InMemoryChatStore(), new FixedClock(Now));
            foreach (var day in days) await Rollups.ReplaceDayAsync(await builder.BuildDayAsync(Tenant, day, Ct), Ct);
        }
    }

    private static DateOnly Day(int march) => new(2026, 3, march);

    private static async Task<World> SeedAsync()
    {
        var world = new World();
        var random = new Random(77);
        string?[] users = ["u1", "u2", null, " u1 "];
        string?[] agents = ["a1", "a2", null];
        string[] currencies = ["USD", "EUR"];
        for (var i = 0; i < 400; i++)
        {
            var at = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero).AddMilliseconds(random.NextInt64(0, 19L * 24 * 3600 * 1000 + 15L * 3600 * 1000));
            if (i % 25 == 0) at = new DateTimeOffset(2026, 3, random.Next(2, 19), 0, 0, 0, TimeSpan.Zero).AddTicks(random.Next(2) == 0 ? -1 : 0);
            await world.Ledger.RecordAsync(new EmbeddingUsageRecord(
                Guid.NewGuid(), Tenant, i % 17 == 0 ? EmbeddingUsagePurpose.GenerationUnpriced : EmbeddingUsagePurpose.ChatCompletion, random.Next(1, 500),
                UserId: users[random.Next(users.Length)], AgentId: agents[random.Next(agents.Length)],
                Cost: random.Next(3) == 0 ? null : random.Next(1, 900) / 100m, Currency: currencies[random.Next(currencies.Length)], Timestamp: at), Ct);
        }

        for (var i = 0; i < 80; i++)
        {
            var at = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero).AddMilliseconds(random.NextInt64(0, 19L * 24 * 3600 * 1000));
            if (i % 10 == 0) at = new DateTimeOffset(2026, 3, random.Next(2, 19), 0, 0, 0, TimeSpan.Zero).AddTicks(random.Next(2) == 0 ? -1 : 0);
            await world.Generation.RecordAsync(new GenerationUsageRecord(
                Guid.NewGuid(), Tenant, new GenerationUsageLineItem("image:per_image", "fal", 1m, 0.5m, random.Next(1, 400) / 100m, currencies[random.Next(currencies.Length)]),
                users[random.Next(users.Length)], null, at, agents[random.Next(agents.Length)]), Ct);
        }

        return world;
    }

    private static async Task<IReadOnlyList<decimal>> UsageAsync(World world, bool rollups)
    {
        // Fixed ids: a second call replaces the budgets instead of adding more of them.
        static Guid Id(int n) => new($"00000000-0000-0000-0000-00000000000{n}");
        await world.Budgets.UpsertAsync(new LariBudget(Id(1), Tenant, LimitType: BudgetLimitType.Tokens, Limit: 10_000_000, Period: BudgetPeriod.Monthly), Ct);
        await world.Budgets.UpsertAsync(new LariBudget(Id(2), Tenant, LimitType: BudgetLimitType.Currency, Limit: 10_000_000, Currency: "USD", Period: BudgetPeriod.Monthly), Ct);
        await world.Budgets.UpsertAsync(new LariBudget(Id(3), Tenant, LimitType: BudgetLimitType.Currency, Limit: 10_000_000, Currency: "EUR", Period: BudgetPeriod.Monthly), Ct);
        await world.Budgets.UpsertAsync(new LariBudget(Id(4), Tenant, "u1", BudgetLimitType.Tokens, Limit: 10_000_000, Period: BudgetPeriod.Monthly), Ct);
        await world.Budgets.UpsertAsync(new LariBudget(Id(5), Tenant, null, BudgetLimitType.Currency, Limit: 10_000_000, Currency: "USD", Period: BudgetPeriod.Lifetime, AgentId: "a1"), Ct);
        var statuses = await world.Service(rollups).GetStatusesAsync(Tenant, Ct);
        return statuses.OrderBy(status => status.Budget.Id).Select(status => status.CurrentUsage).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASettledTotalPlusTheRecentRowsEqualsOneSum(bool rollups)
    {
        var world = await SeedAsync();
        await world.RollAsync(Day(3), Day(4), Day(10), Day(18), Day(19));
        var whole = await UsageAsync(world, rollups: false);

        // With a cache on, the settled part of the period and the recent rows are summed apart.
        world.Ttl = TimeSpan.FromSeconds(5);

        Assert.Equal(whole, await UsageAsync(world, rollups));
    }

    [Fact]
    public async Task RolledDaysPlusTheRawTailEqualTheAllRawSum()
    {
        var world = await SeedAsync();
        var allRaw = await UsageAsync(world, rollups: false);
        await world.RollAsync(Enumerable.Range(1, 18).Select(Day).ToArray());

        var withRollups = await UsageAsync(world, rollups: true);

        Assert.Equal(allRaw, withRollups);
        Assert.All(allRaw, value => Assert.True(value > 0));
    }

    [Fact]
    public async Task ARolledDayIsReadFromTheRollup_AndADirtyDayFromTheRawRows()
    {
        var world = await SeedAsync();
        var allRaw = await UsageAsync(world, rollups: false);
        await world.RollAsync(Enumerable.Range(1, 18).Select(Day).ToArray());
        // A late row lands in a rolled day: the stale rollup does not have it, so the budget (reading the rollup) lags until the day is marked dirty.
        await world.Ledger.RecordAsync(new EmbeddingUsageRecord(
            Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 1_000, UserId: "u1", Cost: 5m, Currency: "USD", Timestamp: new DateTimeOffset(2026, 3, 5, 9, 0, 0, TimeSpan.Zero)), Ct);

        var stale = await UsageAsync(world, rollups: true);
        await world.Rollups.MarkDirtyAsync(Tenant, [Day(5)], Ct);
        var corrected = await UsageAsync(world, rollups: true);
        var raw = await UsageAsync(world, rollups: false);

        Assert.Equal(allRaw, stale);
        Assert.NotEqual(raw, stale);
        Assert.Equal(raw, corrected);
    }

    [Fact]
    public async Task TodayIsAlwaysLive_AndADayThatIsNotOverYetIsNeverReadFromARollup()
    {
        var world = await SeedAsync();
        await world.RollAsync(Day(20)); // a rollup of the current day (an operator's recompute, or a clock that moved back)
        await world.Ledger.RecordAsync(new EmbeddingUsageRecord(
            Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 424_242, UserId: "u1", Cost: 1m, Currency: "USD", Timestamp: Now.AddMinutes(-1)), Ct);

        var live = await UsageAsync(world, rollups: true);
        var raw = await UsageAsync(world, rollups: false);

        Assert.Equal(raw, live);
        Assert.True(raw[0] >= 424_242);
    }

    [Fact]
    public async Task TheTailRangesLeaveOutExactlyTheRolledDays_AndAMidnightRowIsCountedOnce()
    {
        var days = new HashSet<DateOnly> { Day(3), Day(4), Day(7) };

        var ranges = BudgetService.TailRanges(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), days);

        Assert.Equal(
            [
                ((DateTimeOffset?)new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), (DateTimeOffset?)new DateTimeOffset(2026, 3, 3, 0, 0, 0, TimeSpan.Zero)),
                (new DateTimeOffset(2026, 3, 5, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 3, 7, 0, 0, 0, TimeSpan.Zero)),
                (new DateTimeOffset(2026, 3, 8, 0, 0, 0, TimeSpan.Zero), null)
            ],
            ranges);

        // A generation row stamped exactly at the midnight that ends a rolled day belongs to the next day: counted once, in the tail.
        var world = new World();
        await world.Generation.RecordAsync(new GenerationUsageRecord(
            Guid.NewGuid(), Tenant, new GenerationUsageLineItem("image:per_image", "fal", 1m, 3m, 3m), "u1", null, new DateTimeOffset(2026, 3, 8, 0, 0, 0, TimeSpan.Zero)), Ct);
        await world.Generation.RecordAsync(new GenerationUsageRecord(
            Guid.NewGuid(), Tenant, new GenerationUsageLineItem("image:per_image", "fal", 1m, 2m, 2m), "u1", null, new DateTimeOffset(2026, 3, 7, 23, 59, 59, TimeSpan.Zero)), Ct);
        await world.RollAsync(Day(7));
        await world.Budgets.UpsertAsync(new LariBudget(Guid.NewGuid(), Tenant, LimitType: BudgetLimitType.Currency, Limit: 100, Currency: "USD", Period: BudgetPeriod.Monthly), Ct);

        var status = (await world.Service(rollups: true).GetStatusesAsync(Tenant, Ct)).Single();

        Assert.Equal(5m, status.CurrentUsage);
    }

    [Fact]
    public async Task ALifetimeBudgetReadsEveryCleanRolledDay()
    {
        var world = new World();
        for (var i = 0; i < 5; i++)
        {
            await world.Ledger.RecordAsync(new EmbeddingUsageRecord(
                Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 10, UserId: "u", Cost: 1m, Currency: "USD", Timestamp: Now.AddDays(-3 - i)), Ct);
        }

        await world.Budgets.UpsertAsync(new LariBudget(Guid.NewGuid(), Tenant, LimitType: BudgetLimitType.Tokens, Limit: 1000, Period: BudgetPeriod.Lifetime), Ct);
        await world.RollAsync(Enumerable.Range(0, 5).Select(i => DateOnly.FromDateTime(Now.AddDays(-3 - i).UtcDateTime)).ToArray());
        // Drop the raw rows of the rolled days (as the retention does): the lifetime sum survives through the rollups.
        Assert.Equal(5, await world.Ledger.DeleteBeforeAsync(Tenant, Now.AddDays(-1), 100, Ct));

        var status = (await world.Service(rollups: true).GetStatusesAsync(Tenant, Ct)).Single();

        Assert.Equal(50m, status.CurrentUsage);
    }
}
