using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

/// <summary>The builder turns one UTC day of the raw stores into the rows the fold builds, and never mixes in a neighbouring day.</summary>
public sealed class UsageRollupBuilderTests
{
    private static readonly DateOnly Day = new(2026, 3, 10);
    private static readonly DateTimeOffset Midnight = new(2026, 3, 10, 0, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EmbeddingUsageRecord Ledger(DateTimeOffset at, EmbeddingUsagePurpose purpose = EmbeddingUsagePurpose.ChatCompletion, decimal? cost = 0.5m, string? user = "u1")
        => new(Guid.NewGuid(), "t1", purpose, 10, UserId: user, AgentId: "a1", ModuleName: "anthropic", Model: "m1", Cost: cost,
            Currency: "USD", Timestamp: at, InputTokens: 6, OutputTokens: 4, Executor: "lari");

    private static GenerationUsageRecord Generation(DateTimeOffset at)
        => new(Guid.NewGuid(), "t1", new GenerationUsageLineItem("image:per_image", "fal", 2m, 0.1m, 0.2m), "u1", null, at, "a1", "flux");

    [Fact]
    public async Task ASeededDayBuildsTheRowsTheFoldBuilds()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var generation = new InMemoryGenerationUsageStore();
        var sessions = new InMemoryChatStore();
        var inDay = new[]
        {
            Ledger(Midnight), Ledger(Midnight.AddHours(5)), Ledger(Midnight.AddHours(5), cost: null),
            Ledger(Midnight.AddHours(23), EmbeddingUsagePurpose.RagSearch, user: null),
            Ledger(Midnight.AddDays(1).AddTicks(-1))
        };
        // One tick before the day and exactly the next midnight belong to the neighbours.
        var outside = new[] { Ledger(Midnight.AddTicks(-1)), Ledger(Midnight.AddDays(1)) };
        foreach (var row in inDay.Concat(outside)) await ledger.RecordAsync(row, Ct);
        var generationIn = new[] { Generation(Midnight.AddHours(1)), Generation(Midnight.AddHours(9)) };
        foreach (var row in generationIn.Append(Generation(Midnight.AddDays(2)))) await generation.RecordAsync(row, Ct);
        var agent = AgentId.Create();
        var sessionIn = new ChatSession(Guid.NewGuid(), "t1", Midnight.AddHours(3), "u1") { DefaultAgentId = agent };
        await sessions.UpsertAsync(sessionIn, cancellationToken: Ct);
        await sessions.UpsertAsync(new ChatSession(Guid.NewGuid(), "t1", Midnight.AddDays(-1), "u1"), cancellationToken: Ct);

        var built = await new UsageRollupBuilder(ledger, generation, sessions, new FixedClock(Midnight.AddDays(2))).BuildDayAsync("t1", Day, Ct);

        var expected = UsageRollupFold.Ordered(
            UsageRollupFold.FromLedger(inDay)
                .Concat(UsageRollupFold.FromGeneration(generationIn))
                .Concat(UsageRollupFold.FromSessions([sessionIn])));
        Assert.Equal(expected, built.Rows);
        Assert.Equal("t1", built.TenantId);
        Assert.Equal(Day, built.Day);
        Assert.Equal(UsageRollupSchema.Current, built.SchemaVersion);
        Assert.Equal(inDay.Length, built.LedgerRows);
        Assert.Equal(generationIn.Length, built.GenerationRows);
        Assert.Equal(Midnight.AddDays(2), built.RolledAt);
    }

    [Fact]
    public async Task AnEmptyDayBuildsADayWithNoRows()
    {
        var built = await new UsageRollupBuilder(new InMemoryEmbeddingUsageStore(), new InMemoryGenerationUsageStore(), new InMemoryChatStore())
            .BuildDayAsync("t1", Day, Ct);

        Assert.Empty(built.Rows);
        Assert.Equal(0, built.LedgerRows);
        Assert.Equal(0, built.GenerationRows);
    }

    [Fact]
    public async Task ADayThatHitTheAggregationCapIsNeverBuiltAsComplete()
    {
        var capped = new CappedLedger();
        var builder = new UsageRollupBuilder(capped, null, null);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await builder.BuildDayAsync("t1", Day, Ct));
    }

    [Fact]
    public async Task TheBuiltDayIsStoredAndReadBackThroughTheStore()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        await ledger.RecordAsync(Ledger(Midnight.AddHours(2)), Ct);
        var rollups = new InMemoryUsageRollupStore();

        await rollups.ReplaceDayAsync(await new UsageRollupBuilder(ledger, null, null).BuildDayAsync("t1", Day, Ct), Ct);

        var row = Assert.Single(await rollups.ListRowsAsync("t1", [Day], Ct));
        Assert.Equal(1, row.Measures.Calls);
        Assert.Equal(0.5m, row.Measures.Cost);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class CappedLedger : Lari.AI.Core.Billing.Ports.IEmbeddingUsageStore
    {
        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null, DateTimeOffset? until = null,
            int limit = 5000, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<EmbeddingUsageRecord>>([]);

        public ValueTask<UsageAggregateResult> AggregateAsync(
            string tenantId, DateTimeOffset since, DateTimeOffset untilExclusive, long maxRows = 5_000_000,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new UsageAggregateResult([], Truncated: true));
    }
}
