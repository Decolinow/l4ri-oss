using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Xunit;

namespace Lari.AI.Core.Tests.Billing.Domain;

/// <summary>The rollup rules in plain C#: they are the oracle of the store aggregations, so each rule is pinned here.</summary>
public sealed class UsageRollupFoldTests
{
    private static readonly DateTimeOffset Midnight = new(2026, 3, 10, 0, 0, 0, TimeSpan.Zero);

    private static EmbeddingUsageRecord Row(
        DateTimeOffset? at = null, EmbeddingUsagePurpose purpose = EmbeddingUsagePurpose.ChatCompletion, int tokens = 10,
        decimal? cost = 1m, string? currency = "USD", string? user = "u", string? agent = "a", string? provider = "p", string? model = "m",
        string? executor = "lari", string? collection = null)
        => new(Guid.NewGuid(), "t", purpose, tokens, UserId: user, AgentId: agent, ModuleName: provider, Model: model, Cost: cost,
            Currency: currency, Timestamp: at ?? Midnight.AddHours(1), Collection: collection, Executor: executor);

    [Fact]
    public void TheAgentNameIsNotPartOfTheKeyAndTheGreatestTrimmedNameIsKept()
    {
        var rows = UsageRollupFold.FromLedger(
        [
            Row(agent: "a1") with { AgentName = " Beta " },
            Row(agent: "a1") with { AgentName = "Alpha" },
            Row(agent: "a1") with { AgentName = "   " },
            Row(agent: "a1"),
            Row(agent: "a2")
        ]);

        Assert.Equal(2, rows.Count);
        var named = Assert.Single(rows, row => row.AgentId == "a1");
        Assert.Equal("Beta", named.AgentName);
        Assert.Equal(4, named.Measures.Calls);
        Assert.Equal(string.Empty, Assert.Single(rows, row => row.AgentId == "a2").AgentName);
    }

    [Fact]
    public void RowsOfOneDayAndTupleAreMergedAndTheMeasuresAdd()
    {
        var rows = UsageRollupFold.FromLedger(
        [
            Row(tokens: 10, cost: 1m) with { InputTokens = 6, OutputTokens = 4, ReasoningTokens = 2, CacheWrite1hTokens = 1 },
            Row(tokens: 5, cost: 0.5m) with { InputTokens = 3, OutputTokens = 2, IsPartial = true, IsEstimated = true },
            Row(tokens: 0, cost: null) with { UsageUnavailable = true }
        ]);

        var row = Assert.Single(rows);
        Assert.Equal(UsageRollupKind.Ledger, row.Kind);
        Assert.Equal(new DateOnly(2026, 3, 10), row.Day);
        Assert.Equal(
            new UsageMeasures(
                Calls: 3, Tokens: 15, InputTokens: 9, OutputTokens: 6, ReasoningTokens: 2, CacheWrite1hTokens: 1, Cost: 1.5m,
                UnpricedCalls: 1, UnavailableCalls: 1, EstimatedCalls: 1, PartialCalls: 1),
            row.Measures);
    }

    [Fact]
    public void AnUnpricedRowAddsNoCostButCountsAsUnpriced()
    {
        var row = Assert.Single(UsageRollupFold.FromLedger([Row(cost: null), Row(cost: 2m)]));

        Assert.Equal(2m, row.Measures.Cost);
        Assert.Equal(1, row.Measures.UnpricedCalls);
    }

    [Fact]
    public void BlankDimensionsBecomeTheEmptyStringAndABlankCurrencyIsUsd()
    {
        var row = Assert.Single(UsageRollupFold.FromLedger(
            [Row(user: "  ", agent: null, provider: "", model: " ", executor: null, currency: " ")]));

        Assert.Equal((string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "USD"),
            (row.UserId, row.AgentId, row.Provider, row.Model, row.Executor, row.Currency));
    }

    [Fact]
    public void DimensionsAreTrimmedSoTwoSpellingsShareARow()
    {
        var rows = UsageRollupFold.FromLedger([Row(user: "u1"), Row(user: " u1 ")]);

        Assert.Equal(2, Assert.Single(rows).Measures.Calls);
    }

    [Fact]
    public void OnlyAnUnpricedGenerationRowCarriesTheCollectionAsItsOperation()
    {
        var rows = UsageRollupFold.FromLedger(
        [
            Row(purpose: EmbeddingUsagePurpose.GenerationUnpriced, collection: "image", cost: null),
            Row(purpose: EmbeddingUsagePurpose.RagIngest, collection: "docs")
        ]);

        Assert.Equal("image", Assert.Single(rows, r => r.Purpose == (int)EmbeddingUsagePurpose.GenerationUnpriced).Operation);
        Assert.Equal(string.Empty, Assert.Single(rows, r => r.Purpose == (int)EmbeddingUsagePurpose.RagIngest).Operation);
    }

    [Fact]
    public void TheDayIsTheUtcDateAndMidnightBelongsToTheNewDay()
    {
        var rows = UsageRollupFold.FromLedger(
        [
            Row(at: Midnight.AddTicks(-1)),
            Row(at: Midnight),
            Row(at: Midnight.AddTicks(1)),
            Row(at: new DateTimeOffset(2026, 3, 10, 1, 0, 0, TimeSpan.FromHours(3))) // 22:00 UTC the day before
        ]);

        Assert.Equal(2, rows.Single(r => r.Day == new DateOnly(2026, 3, 10)).Measures.Calls);
        Assert.Equal(2, rows.Single(r => r.Day == new DateOnly(2026, 3, 9)).Measures.Calls);
    }

    [Fact]
    public void GenerationRowsFoldUnitsAndCostByProviderModelOperationAndCurrency()
    {
        GenerationUsageRecord Gen(decimal units, decimal total, string currency = "USD")
            => new(Guid.NewGuid(), "t", new GenerationUsageLineItem("image:per_image", "fal", units, total / units, total, currency),
                "u", null, Midnight.AddHours(2), "a", "flux");

        var rows = UsageRollupFold.FromGeneration([Gen(2m, 1m), Gen(1m, 0.25m), Gen(1m, 3m, "EUR")]);

        var usd = rows.Single(r => r.Currency == "USD");
        Assert.Equal(UsageRollupKind.Generation, usd.Kind);
        Assert.Equal((UsageRollupRow.NoPurpose, "fal", "flux", "image:per_image"), (usd.Purpose, usd.Provider, usd.Model, usd.Operation));
        Assert.Equal(new UsageMeasures(Calls: 2, Cost: 1.25m, Units: 3m), usd.Measures);
        Assert.Equal(3m, rows.Single(r => r.Currency == "EUR").Measures.Cost);
    }

    [Fact]
    public void AnUnpricedGenerationRowIsAnUnpricedCallWithNoCost()
    {
        var unpriced = GenerationUsageRecord.ForUnpriced(Guid.NewGuid(), "t", "image", "fal", "mystery", "No price.", "u", timestamp: Midnight.AddHours(2), agentId: "a");
        var priced = new GenerationUsageRecord(
            Guid.NewGuid(), "t", new GenerationUsageLineItem("image:per_image", "fal", 1m, 0.5m, 0.5m), "u", null, Midnight.AddHours(2), "a", "mystery");

        var rows = UsageRollupFold.FromGeneration([unpriced, unpriced with { Id = Guid.NewGuid() }, priced]);

        var unknown = rows.Single(r => r.Operation == "image");
        Assert.Equal(new UsageMeasures(Calls: 2, UnpricedCalls: 2), unknown.Measures);
        Assert.Null(unpriced.Cost);
        Assert.Equal(new UsageMeasures(Calls: 1, Cost: 0.5m, Units: 1m), rows.Single(r => r.Operation == "image:per_image").Measures);
    }

    [Fact]
    public void SessionsAreCountedByCreationDayUserAndDefaultAgent()
    {
        var agent = AgentId.Create();
        var rows = UsageRollupFold.FromSessions(
        [
            new ChatSession(Guid.NewGuid(), "t", Midnight.AddHours(1), "u") { DefaultAgentId = agent },
            new ChatSession(Guid.NewGuid(), "t", Midnight.AddHours(2), "u") { DefaultAgentId = agent },
            new ChatSession(Guid.NewGuid(), "t", Midnight.AddHours(3))
        ]);

        var counted = rows.Single(r => r.AgentId.Length > 0);
        Assert.Equal((UsageRollupKind.SessionsStarted, "u", agent.Value.ToString(), 2L), (counted.Kind, counted.UserId, counted.AgentId, counted.Measures.Sessions));
        Assert.Equal(1, rows.Single(r => r.AgentId.Length == 0).Measures.Sessions);
    }

    [Fact]
    public void TheBudgetSumsLeaveOutUnpricedGenerationRowsAndGroupByUserAgentAndCurrency()
    {
        var totals = UsageRollupFold.SumLedger(
        [
            Row(tokens: 10, cost: 1m),
            Row(tokens: 5, cost: null),
            Row(tokens: 7, cost: 2m, currency: "EUR"),
            Row(purpose: EmbeddingUsagePurpose.GenerationUnpriced, tokens: 0, cost: null),
            Row(user: null, agent: "", tokens: 3, cost: 0.5m)
        ]);

        Assert.Equal(3, totals.Count);
        Assert.Equal(new UsageLedgerTotal("u", "a", "USD", 15, 1m), totals.Single(t => t.UserId == "u" && t.Currency == "USD"));
        Assert.Equal(new UsageLedgerTotal("u", "a", "EUR", 7, 2m), totals.Single(t => t.Currency == "EUR"));
        Assert.Equal(new UsageLedgerTotal(null, null, "USD", 3, 0.5m), totals.Single(t => t.UserId is null));
    }

    [Fact]
    public void TheBudgetSumsCarryTheCacheTokensOfTheRows()
    {
        var totals = UsageRollupFold.SumLedger(
        [
            Row(tokens: 6, cost: 1m) with { CacheWriteTokens = 3129, CacheReadTokens = 3000 },
            Row(tokens: 4, cost: 1m) with { CacheReadTokens = 10 }
        ]);

        Assert.Equal(new UsageLedgerTotal("u", "a", "USD", 10, 2m, CacheReadTokens: 3010, CacheWriteTokens: 3129), Assert.Single(totals));
    }

    [Fact]
    public void CountByDayIsOrderedOldestFirst()
    {
        var counts = UsageRollupFold.CountByDay([Midnight.AddDays(1), Midnight, Midnight.AddHours(5)]);

        Assert.Equal([new UsageDayCount(new DateOnly(2026, 3, 10), 2), new UsageDayCount(new DateOnly(2026, 3, 11), 1)], counts);
    }

    [Fact]
    public void TheResultDoesNotDependOnTheOrderOfTheRows()
    {
        var rows = Enumerable.Range(0, 50)
            .Select(i => Row(at: Midnight.AddMinutes(i * 40), tokens: i, cost: i % 3 == 0 ? null : i / 10m, user: $"u{i % 4}"))
            .ToArray();

        Assert.Equal(UsageRollupFold.FromLedger(rows), UsageRollupFold.FromLedger(rows.AsEnumerable().Reverse()));
    }

    [Fact]
    public void TheMeasuresOfTwoRowsAdd()
    {
        var sum = new UsageMeasures(Calls: 1, Tokens: 2, Cost: 1.5m, Units: 1m) + new UsageMeasures(Calls: 2, Tokens: 3, Cost: 0.5m, Sessions: 4);

        Assert.Equal(new UsageMeasures(Calls: 3, Tokens: 5, Cost: 2m, Units: 1m, Sessions: 4), sum);
    }
}
