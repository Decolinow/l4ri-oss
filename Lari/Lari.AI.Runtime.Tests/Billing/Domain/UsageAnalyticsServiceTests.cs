using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

/// <summary>The usage report is built from the ledger rows, the generation rows and the sessions created in the window.</summary>
public class UsageAnalyticsServiceTests
{
    private const string Tenant = "tenant-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EmbeddingUsageRecord Chat(
        DateTimeOffset at, int tokens, decimal? cost = 0.5m, string? user = "user-a", string? agent = null,
        string provider = "openrouter", string model = "gpt-4o", string? executor = "lari", string? session = null, int? cacheRead = null, int? cacheWrite = null)
        => new(Guid.CreateVersion7(), Tenant, EmbeddingUsagePurpose.ChatCompletion, tokens, user, session, null, agent, provider, model, cost, "USD", at,
            InputTokens: tokens, OutputTokens: 0, CacheReadTokens: cacheRead, CacheWriteTokens: cacheWrite, Executor: executor);

    private static async Task<UsageAnalyticsService> ServiceAsync(
        IEnumerable<EmbeddingUsageRecord> ledger, IEnumerable<ChatSession>? sessions = null, IEnumerable<GenerationUsageRecord>? generation = null)
    {
        var ledgerStore = new InMemoryEmbeddingUsageStore();
        foreach (var row in ledger) await ledgerStore.RecordAsync(row, Ct);
        var sessionStore = new InMemoryChatStore();
        foreach (var session in sessions ?? []) await sessionStore.UpsertAsync(session, cancellationToken: Ct);
        var generationStore = new InMemoryGenerationUsageStore();
        foreach (var row in generation ?? []) await generationStore.RecordAsync(row, Ct);
        return new UsageAnalyticsService(sessionStore, ledgerStore, generationStore);
    }

    private static DateTimeOffset Ago(int days) => DateTimeOffset.UtcNow.AddDays(-days);

    [Fact]
    public async Task GetReportAsync_AggregatesTotalsAcrossLedgerRows()
    {
        var agent = AgentId.Create().Value.ToString();
        var service = await ServiceAsync(
            [Chat(Ago(1), 100, 1.5m, "user-a", agent), Chat(Ago(2), 200, 2.5m, "user-b", agent)],
            [new ChatSession(Guid.NewGuid(), Tenant, Ago(1), "user-a"), new ChatSession(Guid.NewGuid(), Tenant, Ago(2), "user-b")]);

        var report = await service.GetReportAsync(Tenant, Ago(7), DateTimeOffset.UtcNow, Ct);

        Assert.Equal(2, report.SessionCount);
        Assert.Equal(300, report.TotalTokens);
        Assert.Equal(4.0m, report.TotalCost);
        Assert.Equal("USD", report.Currency);
    }

    [Fact]
    public async Task GetReportAsync_CountsEverySessionCreatedInTheWindowBeyondOnePage()
    {
        var agent = AgentId.Create();
        var sessions = Enumerable.Range(0, 5_300)
            .Select(index => new ChatSession(Guid.NewGuid(), Tenant, Ago(1 + index % 5), "user-a") { DefaultAgentId = agent })
            .ToArray();
        var service = await ServiceAsync([], sessions);

        var report = await service.GetReportAsync(Tenant, Ago(7), DateTimeOffset.UtcNow, Ct);

        Assert.Equal(5_300, report.SessionCount);
        Assert.Equal(5_300, report.ByAgent.Single().SessionCount);
        Assert.Equal(0, report.TotalTokens);
    }

    [Fact]
    public async Task GetReportAsync_GroupsByAgentAndUser()
    {
        var agentA = AgentId.Create().Value.ToString();
        var agentB = AgentId.Create().Value.ToString();
        var service = await ServiceAsync(
            [Chat(Ago(1), 100, 1m, "user-a", agentA), Chat(Ago(1), 100, 1m, "user-a", agentA), Chat(Ago(1), 50, 0.5m, "user-b", agentB)],
            [
                new ChatSession(Guid.NewGuid(), Tenant, Ago(1), "user-a") { DefaultAgentId = new AgentId(Guid.Parse(agentA)) },
                new ChatSession(Guid.NewGuid(), Tenant, Ago(1), "user-a") { DefaultAgentId = new AgentId(Guid.Parse(agentA)) },
                new ChatSession(Guid.NewGuid(), Tenant, Ago(1), "user-b") { DefaultAgentId = new AgentId(Guid.Parse(agentB)) }
            ]);

        var report = await service.GetReportAsync(Tenant, Ago(7), DateTimeOffset.UtcNow, Ct);

        Assert.Equal(2, report.ByAgent.Count);
        Assert.Equal(2, report.ByUser.Count);
        var agentASummary = report.ByAgent.Single(summary => summary.AgentId == agentA);
        Assert.Equal(2, agentASummary.SessionCount);
        Assert.Equal(200, agentASummary.TotalTokens);
        Assert.Equal(2m, agentASummary.TotalCost);
        Assert.Equal(2, report.ByUser.Single(summary => summary.UserId == "user-a").SessionCount);
    }

    [Fact]
    public async Task GetReportAsync_ExcludesRowsAndSessionsOutsideTheRange()
    {
        var service = await ServiceAsync(
            [Chat(Ago(1), 100, 1m), Chat(Ago(40), 999, 99m)],
            [new ChatSession(Guid.NewGuid(), Tenant, Ago(1), "user-a"), new ChatSession(Guid.NewGuid(), Tenant, Ago(40), "user-a")]);

        var report = await service.GetReportAsync(Tenant, Ago(7), DateTimeOffset.UtcNow, Ct);

        Assert.Equal(1, report.SessionCount);
        Assert.Equal(100, report.TotalTokens);
        Assert.Equal(1m, report.TotalCost);
    }

    [Fact]
    public async Task GetReportAsync_BuildsOneDailyBucketPerCalendarDayOfTheCall()
    {
        var service = await ServiceAsync(
            [Chat(Ago(1), 100, 1m), Chat(Ago(1), 100, 1m), Chat(Ago(2), 50, 0.5m, cacheRead: 7, cacheWrite: 3)],
            [new ChatSession(Guid.NewGuid(), Tenant, Ago(2), "user-a")]);

        var report = await service.GetReportAsync(Tenant, Ago(7), DateTimeOffset.UtcNow, Ct);

        Assert.Equal(2, report.DailyBuckets.Count);
        var older = report.DailyBuckets[0];
        Assert.Equal((1, 50L, 0.5m, 7L, 3L), (older.SessionCount, older.TotalTokens, older.TotalCost, older.CacheReadTokens, older.CacheWriteTokens));
        Assert.Equal((0, 200L, 2m), (report.DailyBuckets[1].SessionCount, report.DailyBuckets[1].TotalTokens, report.DailyBuckets[1].TotalCost));
    }

    [Fact]
    public async Task GetReportAsync_AggregatesPerModelUsage()
    {
        var service = await ServiceAsync(
        [
            Chat(Ago(1), 100, 0.5m, model: "gpt-4o"), Chat(Ago(2), 200, 1.0m, model: "gpt-4o"), Chat(Ago(2), 20, 0.01m, model: "gpt-4o-mini")
        ]);

        var report = await service.GetReportAsync(Tenant, Ago(7), DateTimeOffset.UtcNow, Ct);

        Assert.Equal(2, report.ByModel.Count);
        var gpt4o = report.ByModel.Single(item => item.ModelId == "gpt-4o");
        Assert.Equal((300L, 1.5m, "openrouter"), (gpt4o.TotalTokens, gpt4o.TotalCost, gpt4o.Provider));
        Assert.Equal((20L, 0.01m), (report.ByModel.Single(item => item.ModelId == "gpt-4o-mini").TotalTokens, report.ByModel.Single(item => item.ModelId == "gpt-4o-mini").TotalCost));
    }

    [Fact]
    public async Task GetReportAsync_BuildsEmbeddingSplitByPurposeFromTheStoredCosts()
    {
        var now = DateTimeOffset.UtcNow;
        var service = await ServiceAsync(
        [
            new EmbeddingUsageRecord(Guid.CreateVersion7(), Tenant, EmbeddingUsagePurpose.RagIngest, 1_000_000, ModuleName: "openrouter", Model: "text-embedding-3-small", Cost: 0.02m, Currency: "USD", Timestamp: now.AddDays(-1)),
            new EmbeddingUsageRecord(Guid.CreateVersion7(), Tenant, EmbeddingUsagePurpose.RagSearch, 100, ModuleName: "openrouter", Model: "text-embedding-3-small", Cost: 0.000002m, Currency: "USD", Timestamp: now),
            new EmbeddingUsageRecord(Guid.CreateVersion7(), Tenant, EmbeddingUsagePurpose.RagSearch, 50, Cost: 0.25m, Currency: "USD", Timestamp: now),
            // No stored cost: unpriced, never priced later by chance.
            new EmbeddingUsageRecord(Guid.CreateVersion7(), Tenant, EmbeddingUsagePurpose.RagSearch, 10, ModuleName: "openrouter", Model: "text-embedding-3-small", Timestamp: now)
        ]);

        var report = await service.GetReportAsync(Tenant, now.AddDays(-7), now.AddDays(1), Ct);

        Assert.Equal(2, report.EmbeddingByPurpose.Count);
        var ingest = report.EmbeddingByPurpose.Single(item => item.Purpose == nameof(EmbeddingUsagePurpose.RagIngest));
        Assert.Equal((1_000_000L, 0.02m), (ingest.Tokens, ingest.Cost));
        var search = report.EmbeddingByPurpose.Single(item => item.Purpose == nameof(EmbeddingUsagePurpose.RagSearch));
        Assert.Equal((160L, 0.250002m), (search.Tokens, search.Cost));
        Assert.Equal(1, report.Supporting.UnpricedCalls);
    }

    [Fact]
    public async Task GetReportAsync_UntilIsInclusive_AndLaterRowsAreExcluded()
    {
        var until = new DateTimeOffset(2026, 3, 10, 12, 0, 0, TimeSpan.Zero);
        var service = await ServiceAsync(
            [Chat(until, 10, 1m), Chat(until.AddTicks(1), 999, 99m), Chat(until.AddDays(-30), 5, 1m)],
            [new ChatSession(Guid.NewGuid(), Tenant, until, "u"), new ChatSession(Guid.NewGuid(), Tenant, until.AddDays(5), "u")]);

        var report = await service.GetReportAsync(Tenant, until.AddDays(-7), until, Ct);

        Assert.Equal(1, report.SessionCount);
        Assert.Equal(10, report.TotalTokens);
        Assert.Equal(1m, report.TotalCost);
    }

    [Fact]
    public async Task GetReportAsync_TotalsIncludeSupportingAndGenerationCost_ButGenerationUnitsAreNeverTokens()
    {
        var now = DateTimeOffset.UtcNow;
        var service = await ServiceAsync(
            [
                Chat(now.AddDays(-2), 100, 1m),
                new EmbeddingUsageRecord(Guid.CreateVersion7(), Tenant, EmbeddingUsagePurpose.RagIngest, 1_000_000, Cost: 0.02m, Currency: "USD", Timestamp: now.AddDays(-1))
            ],
            generation:
            [
                new GenerationUsageRecord(Guid.NewGuid(), Tenant, new GenerationUsageLineItem("image:per_image", "fal", 2m, 0.1m, 0.2m), "user-a", null, now.AddDays(-1), null, "flux"),
                new GenerationUsageRecord(Guid.NewGuid(), Tenant, new GenerationUsageLineItem("speech:per_1k_chars", "elevenlabs", 3m, 0.05m, 0.15m), "user-a", null, now.AddDays(-1))
            ]);

        var report = await service.GetReportAsync(Tenant, now.AddDays(-7), now.AddDays(1), Ct);

        Assert.Equal(100 + 1_000_000, report.TotalTokens);
        Assert.Equal(1m + 0.02m + 0.2m + 0.15m, report.TotalCost);
        Assert.Equal(2, report.ByGeneration.Count);
        Assert.Equal(1m + 0.02m + 0.2m + 0.15m, report.ByUser.Sum(user => user.TotalCost));
    }

    [Fact]
    public async Task GetReportAsync_TheCurrencyIsTheOneWithTheLargestCost_UsdWhenNothingIsPriced()
    {
        var now = DateTimeOffset.UtcNow;
        var priced = await ServiceAsync(
        [
            Chat(now.AddDays(-1), 10, 1m) with { Currency = "USD" },
            Chat(now.AddDays(-1), 10, 5m) with { Currency = "EUR" }
        ]);
        var unpriced = await ServiceAsync([Chat(now.AddDays(-1), 10, null)]);

        var multi = await priced.GetReportAsync(Tenant, now.AddDays(-7), now, Ct);
        var none = await unpriced.GetReportAsync(Tenant, now.AddDays(-7), now, Ct);

        Assert.Equal("EUR", multi.Currency);
        Assert.Equal(["EUR", "USD"], multi.Currencies);
        Assert.Equal("USD", none.Currency);
        Assert.Empty(none.Currencies);
    }
}
