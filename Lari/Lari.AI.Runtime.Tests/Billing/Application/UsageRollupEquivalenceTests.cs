using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>
/// The report that reads rolled days equals the report that reads only raw rows, field by field, whatever the window: aligned to
/// midnight, cutting days at a time of day, or straddling the newest rolled day. Days that are dirty or were never rolled come
/// from the raw stores, so a stale or missing rollup never changes a figure.
/// </summary>
public sealed class UsageRollupEquivalenceTests
{
    private const string Tenant = "t1";
    private static readonly DateTimeOffset Day0 = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class World
    {
        public InMemoryEmbeddingUsageStore Ledger { get; } = new();
        public InMemoryGenerationUsageStore Generation { get; } = new();
        public InMemoryChatStore Sessions { get; } = new();
        public InMemoryUsageRollupStore Rollups { get; } = new();

        public UsageAnalyticsService Service(bool rollupsEnabled = true)
            => new(Sessions, Ledger, Generation, Rollups, new UsageAnalyticsOptions { RollupsEnabled = rollupsEnabled });

        public async Task RollAsync(params DateOnly[] days)
        {
            var builder = new UsageRollupBuilder(Ledger, Generation, Sessions, new FixedClock(Day0.AddDays(30)));
            foreach (var day in days) await Rollups.ReplaceDayAsync(await builder.BuildDayAsync(Tenant, day, Ct), Ct);
        }
    }

    private static async Task<World> SeedAsync()
    {
        var world = new World();
        var random = new Random(26112026);
        string?[] users = ["u1", "u2", " u1 ", null, ""];
        string?[] agents = [AgentId.Create().Value.ToString(), AgentId.Create().Value.ToString(), null];
        string?[] models = ["m1", "m2", null];
        string?[] providers = ["anthropic", "openai", null];
        string?[] executors = ["lari", "claude-code", null];
        string?[] currencies = ["USD", "EUR", null];
        var purposes = Enum.GetValues<EmbeddingUsagePurpose>();
        for (var i = 0; i < 900; i++)
        {
            var at = Day0.AddMilliseconds(random.NextInt64(0, 12L * 24 * 3600 * 1000));
            if (i % 40 == 0) at = Day0.AddDays(random.Next(1, 11)).AddTicks(random.Next(2) == 0 ? -1 : 0);
            var priced = random.Next(10) < 7;
            int? Maybe(int max) => random.Next(3) == 0 ? null : random.Next(max);
            await world.Ledger.RecordAsync(new EmbeddingUsageRecord(
                Guid.NewGuid(), Tenant, purposes[random.Next(purposes.Length)], random.Next(0, 4000),
                UserId: users[random.Next(users.Length)], AgentId: agents[random.Next(agents.Length)], ModuleName: providers[random.Next(providers.Length)],
                Model: models[random.Next(models.Length)], Cost: priced ? random.Next(0, 50_000) / 10_000m : null,
                Currency: currencies[random.Next(currencies.Length)], Timestamp: at, Collection: "image",
                InputTokens: Maybe(3000), OutputTokens: Maybe(900), CacheReadTokens: Maybe(2000), CacheWriteTokens: Maybe(400),
                UsageUnavailable: random.Next(12) == 0, IsPartial: random.Next(9) == 0, IsEstimated: random.Next(11) == 0,
                ReasoningTokens: Maybe(500), CacheWrite1hTokens: Maybe(100), Executor: executors[random.Next(executors.Length)]), Ct);
        }

        for (var i = 0; i < 80; i++)
        {
            var at = Day0.AddMilliseconds(random.NextInt64(0, 12L * 24 * 3600 * 1000));
            var units = random.Next(1, 500) / 100m;
            await world.Generation.RecordAsync(new GenerationUsageRecord(
                Guid.NewGuid(), Tenant,
                new GenerationUsageLineItem(i % 2 == 0 ? "image:per_image" : "speech:per_1k_chars", i % 3 == 0 ? "fal" : "elevenlabs", units, 0.05m, units * 0.05m, i % 5 == 0 ? "EUR" : "USD"),
                users[random.Next(users.Length)], null, at, agents[random.Next(agents.Length)], models[random.Next(models.Length)]), Ct);
        }

        for (var i = 0; i < 120; i++)
        {
            var at = Day0.AddMilliseconds(random.NextInt64(0, 12L * 24 * 3600 * 1000));
            var agent = agents[random.Next(agents.Length)];
            await world.Sessions.UpsertAsync(
                new ChatSession(Guid.NewGuid(), Tenant, at, users[random.Next(users.Length)])
                {
                    DefaultAgentId = agent is null ? null : new AgentId(Guid.Parse(agent))
                }, cancellationToken: Ct);
        }

        return world;
    }

    private static string Print(UsageAnalyticsReport report)
        => JsonSerializer.Serialize(report with { RolledDays = 0, RawDays = 0 });

    public static IEnumerable<object[]> Windows()
    {
        // aligned to midnight: whole days 2 to 8
        yield return [Day0.AddDays(2), Day0.AddDays(9).AddTicks(-1)];
        // cutting the first and the last day at a time of day
        yield return [Day0.AddDays(1).AddHours(7), Day0.AddDays(9).AddHours(3)];
        // straddling the newest rolled day (days 0 to 6 are rolled): the window ends inside day 7 and inside day 6
        yield return [Day0, Day0.AddDays(7).AddHours(5)];
        yield return [Day0.AddDays(3), Day0.AddDays(6).AddHours(23).AddMinutes(59)];
        // one day, a few milliseconds around midnight, and the whole data
        yield return [Day0.AddDays(4), Day0.AddDays(5).AddTicks(-1)];
        yield return [Day0.AddDays(4).AddMilliseconds(-1), Day0.AddDays(4).AddMilliseconds(1)];
        yield return [Day0.AddDays(-2), Day0.AddDays(14)];
    }

    [Theory]
    [MemberData(nameof(Windows))]
    public async Task TheReportWithRollupsEqualsTheRawReport(DateTimeOffset since, DateTimeOffset until)
    {
        var world = await SeedAsync();
        await world.RollAsync(Enumerable.Range(0, 7).Select(offset => DateOnly.FromDateTime(Day0.AddDays(offset).UtcDateTime)).ToArray());
        var service = world.Service();

        var withRollups = await service.GetReportAsync(Tenant, since, until, Ct);
        var raw = await service.GetReportAsync(Tenant, since, until, Ct, UsageReportSource.Raw);

        Assert.Equal(Print(raw), Print(withRollups));
        Assert.Equal(0, raw.RolledDays);
        Assert.Equal(raw.RawDays, withRollups.RolledDays + withRollups.RawDays);
    }

    [Fact]
    public async Task ADirtyOrMissingDayIsReadRawSoTheFiguresNeverChange()
    {
        var world = await SeedAsync();
        var days = Enumerable.Range(0, 7).Select(offset => DateOnly.FromDateTime(Day0.AddDays(offset).UtcDateTime)).ToArray();
        await world.RollAsync(days);
        // A late row lands in a rolled day, and the day is marked dirty: its (stale) rollup is not read.
        await world.Ledger.RecordAsync(new EmbeddingUsageRecord(
            Guid.NewGuid(), Tenant, EmbeddingUsagePurpose.ChatCompletion, 777, UserId: "late", Cost: 9m, Currency: "USD", Timestamp: Day0.AddDays(2).AddHours(1)), Ct);
        var service = world.Service();
        var window = (Since: Day0, Until: Day0.AddDays(8).AddTicks(-1));

        var stale = await service.GetReportAsync(Tenant, window.Since, window.Until, Ct);
        await world.Rollups.MarkDirtyAsync(Tenant, [days[2]], Ct);
        var corrected = await service.GetReportAsync(Tenant, window.Since, window.Until, Ct);
        var raw = await service.GetReportAsync(Tenant, window.Since, window.Until, Ct, UsageReportSource.Raw);

        Assert.NotEqual(Print(raw), Print(stale));
        Assert.Equal(Print(raw), Print(corrected));
        Assert.Contains(corrected.ByUser, user => user.UserId == "late");
        Assert.Equal(6, corrected.RolledDays);
    }

    [Fact]
    public async Task WithRollupsSwitchedOffOrNoStoreTheWholeWindowIsRaw()
    {
        var world = await SeedAsync();
        await world.RollAsync(DateOnly.FromDateTime(Day0.AddDays(1).UtcDateTime));
        var window = (Since: Day0, Until: Day0.AddDays(5));

        var off = await world.Service(rollupsEnabled: false).GetReportAsync(Tenant, window.Since, window.Until, Ct);
        var noStore = await new UsageAnalyticsService(world.Sessions, world.Ledger, world.Generation, null, new UsageAnalyticsOptions { RollupsEnabled = true })
            .GetReportAsync(Tenant, window.Since, window.Until, Ct);

        Assert.Equal(0, off.RolledDays);
        Assert.Equal(0, noStore.RolledDays);
        Assert.Equal(6, off.RawDays);
    }

    [Fact]
    public async Task ASchemaMismatchedDayIsReadRaw()
    {
        var world = await SeedAsync();
        var day = DateOnly.FromDateTime(Day0.AddDays(1).UtcDateTime);
        var built = await new UsageRollupBuilder(world.Ledger, world.Generation, world.Sessions).BuildDayAsync(Tenant, day, Ct);
        await world.Rollups.ReplaceDayAsync(built with { SchemaVersion = UsageRollupSchema.Current + 1, Rows = [] }, Ct);

        var report = await world.Service().GetReportAsync(Tenant, Day0, Day0.AddDays(3), Ct);
        var raw = await world.Service().GetReportAsync(Tenant, Day0, Day0.AddDays(3), Ct, UsageReportSource.Raw);

        Assert.Equal(0, report.RolledDays);
        Assert.Equal(Print(raw), Print(report));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
