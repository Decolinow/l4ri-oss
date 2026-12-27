using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

/// <summary>
/// Budget-progress report: server-computed spend vs limit per active
/// budget, reusing the exact enforcement semantics of
/// <see cref="BudgetService"/> (period window, user/agent scope, embedding
/// ledger inclusion, cache-read pricing) so the admin view never diverges
/// from what the runtime enforces.
/// </summary>
public sealed class BudgetProgressServiceTests
{
    /// <summary>A priced chat-completion row of the usage ledger, the unit the budgets are summed from.</summary>
    private static EmbeddingUsageRecord ChatRow(int tokens, decimal? cost = null, string? agent = null)
        => new(
            Guid.CreateVersion7(),
            "tenant-1",
            EmbeddingUsagePurpose.ChatCompletion,
            tokens,
            UserId: "user-1",
            AgentId: agent,
            Cost: cost,
            Currency: "USD",
            Timestamp: DateTimeOffset.UtcNow);

    [Fact]
    public async Task Report_GroupsActiveBudgetsByScopeAndCarriesAgentBreakdown()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var service = new BudgetProgressService(new BudgetService(store));

        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 1000,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                "user-1",
                BudgetLimitType.Tokens,
                Limit: 500,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                AgentId: "agent-1",
                Limit: 200,
                Period: BudgetPeriod.Weekly),
            cancellationToken);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                IsActive: false,
                Limit: 1,
                Period: BudgetPeriod.Daily),
            cancellationToken);

        var report = await service.GetReportAsync("tenant-1", cancellationToken);

        Assert.Equal(3, report.Budgets.Count);
        Assert.Single(report.TenantBudgets);
        Assert.Single(report.UserBudgets);
        Assert.Single(report.AgentBudgets);
        // Ordering: tenant scope first, then user scope.
        Assert.Equal(BudgetScope.Tenant, report.Budgets[0].Scope);
        // Inactive budgets are excluded from progress (nothing to enforce).
        Assert.DoesNotContain(report.Budgets, progress => progress.Period == BudgetPeriod.Daily);
        // Agent breakdown is carried on the row so the panel can group by agent.
        var agentProgress = Assert.Single(report.Budgets, progress => progress.AgentId == "agent-1");
        // An agent-scoped budget reports the Agent scope and its target, not the tenant scope.
        Assert.Equal(BudgetScope.Agent, agentProgress.Scope);
        Assert.Equal("agent-1", agentProgress.ScopeTarget);
        Assert.Equal("user-1", report.UserBudgets[0].ScopeTarget);
        Assert.Null(report.TenantBudgets[0].ScopeTarget);
        Assert.StartsWith("Weekly · from ", agentProgress.PeriodLabel);
    }

    [Fact]
    public async Task Report_MarksBreachedAndApproachingFlags()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var service = new BudgetProgressService(new BudgetService(store, ledger));

        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 100,
                AlertThreshold: 0.8m,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                Limit: 100,
                AlertThreshold: 0.8m,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await ledger.RecordAsync(ChatRow(tokens: 110), cancellationToken);
        await ledger.RecordAsync(ChatRow(tokens: 0, cost: 90m), cancellationToken);

        var report = await service.GetReportAsync("tenant-1", cancellationToken);

        var breached = Assert.Single(report.Budgets, progress => progress.IsBreached);
        Assert.Equal(BudgetLimitType.Tokens, breached.LimitType);
        Assert.Equal(110m, breached.CurrentSpend);
        Assert.Equal(0m, breached.Remaining);

        var approaching = Assert.Single(report.Budgets, progress => progress.IsApproaching);
        Assert.False(approaching.IsBreached);
        Assert.Equal(90m, approaching.CurrentSpend);
        Assert.Equal(0.9m, approaching.UsagePercentage);
    }

    [Fact]
    public async Task Report_IncludesEmbeddingLedgerTokensInTokenBudgetSpend()
    {
        // memory/RAG embeddings are recorded in the ledger; the progress
        // spend must count them, mirroring enforcement.
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var embeddings = new InMemoryEmbeddingUsageStore();
        var service = new BudgetProgressService(new BudgetService(store, embeddings));

        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 100,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await embeddings.RecordAsync(ChatRow(tokens: 50), cancellationToken);
        await embeddings.RecordAsync(
            new EmbeddingUsageRecord(
                Guid.CreateVersion7(),
                "tenant-1",
                EmbeddingUsagePurpose.RagIngest,
                Tokens: 70,
                Timestamp: DateTimeOffset.UtcNow),
            cancellationToken);

        var report = await service.GetReportAsync("tenant-1", cancellationToken);
        var progress = Assert.Single(report.Budgets);

        Assert.Equal(120m, progress.CurrentSpend);
        Assert.True(progress.IsBreached);
    }

    [Fact]
    public async Task Report_IncludesCacheReadPricedCostAndEmbeddingCostInCurrencyBudgetSpend()
    {
        // cache-read tokens are excluded from TokenUsage.TotalTokens but
        // priced into session cost by DefaultCostCalculator; a currency
        // budget's spend must carry that cost, plus the embedding ledger.
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var embeddings = new InMemoryEmbeddingUsageStore();
        var pricing = new ModelPricing("gpt-4o", 3m, 15m, PricePer1MCacheRead: 2m);
        var sessionCost = new DefaultCostCalculator().Calculate(
            new TokenUsage(1000, 500, CacheReadTokens: 300),
            pricing);
        var service = new BudgetProgressService(new BudgetService(store, embeddings));

        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                Limit: 100m,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await embeddings.RecordAsync(ChatRow(tokens: 0, cost: sessionCost), cancellationToken);
        await embeddings.RecordAsync(
            new EmbeddingUsageRecord(
                Guid.CreateVersion7(),
                "tenant-1",
                EmbeddingUsagePurpose.MemorySearch,
                Tokens: 1000,
                Cost: 60m,
                Timestamp: DateTimeOffset.UtcNow),
            cancellationToken);

        var report = await service.GetReportAsync("tenant-1", cancellationToken);
        var progress = Assert.Single(report.Budgets);

        Assert.Equal(0.0111m, sessionCost);
        Assert.Equal(60m + sessionCost, progress.CurrentSpend);
        Assert.Equal("USD", progress.Currency);
    }

    [Fact]
    public async Task Report_CountsCacheWritesInFullAndCacheReadsAtTheWeightInTokenBudgetSpend()
    {
        // A cached call reports input and output apart from the cache: only 6 tokens in all, yet it processed over 6,000.
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var service = new BudgetProgressService(new BudgetService(store, ledger));
        await store.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Tokens, Limit: 10_000, Period: BudgetPeriod.Monthly),
            cancellationToken);
        await ledger.RecordAsync(
            ChatRow(tokens: 6) with { InputTokens = 2, OutputTokens = 4, CacheWriteTokens = 3129, CacheReadTokens = 3000 },
            cancellationToken);

        var progress = Assert.Single((await service.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        var weighted = 6 + 3129 + (long)decimal.Ceiling(3000 * TokenBudgetWeights.CacheReadWeight);
        Assert.Equal(weighted, progress.CurrentSpend);
    }

    [Fact]
    public async Task Report_LifetimeBudgetHasLifetimePeriodLabel()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var service = new BudgetProgressService(new BudgetService(store));
        await store.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                Limit: 100m,
                Period: BudgetPeriod.Lifetime),
            cancellationToken);

        var report = await service.GetReportAsync("tenant-1", cancellationToken);
        var progress = Assert.Single(report.Budgets);

        Assert.Equal("Lifetime", progress.PeriodLabel);
        Assert.Equal(0m, progress.CurrentSpend);
        Assert.False(progress.IsApproaching);
        Assert.False(progress.IsBreached);
    }

    [Fact]
    public async Task Report_ABudgetWithAUserAndAnAgentKeepsTheUserScope_AndCarriesTheAgentId()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var store = new InMemoryBudgetStore();
        var service = new BudgetProgressService(new BudgetService(store));
        await store.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", "user-1", BudgetLimitType.Tokens, Limit: 100, AgentId: "agent-1", Period: BudgetPeriod.Monthly),
            cancellationToken);

        var progress = Assert.Single((await service.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        Assert.Equal(BudgetScope.User, progress.Scope);
        Assert.Equal("user-1", progress.ScopeTarget);
        Assert.Equal("agent-1", progress.AgentId);
    }

    private sealed class FixedPricing(ModelPricing? pricing) : Lari.AI.Core.Billing.Ports.IPricingService
    {
        public Task<ModelPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult(pricing);
    }

    private static AgentDefinition Agent(string name, int prompt, bool enabled = true, string executionKind = AgentExecutionKinds.Lari, int? maxOutput = null)
        => AgentDefinitions.CreateDefault(name, "d", new string('p', prompt), chatClientName: "prov", modelId: "model-x") with
        {
            IsEnabled = enabled,
            ExecutionKind = executionKind,
            MaxOutputTokens = maxOutput,
        };

    private static PreflightOptions NoAssumptions() => new() { BuiltInToolTokens = 0, TypicalHistoryTokens = 0, TypicalUserTurnTokens = 0 };

    private sealed record Harness(
        BudgetProgressService Service, InMemoryBudgetStore Budgets, InMemoryEmbeddingUsageStore Ledger, BudgetService Budget);

    private static Harness Create(IPreflightEstimator estimator, Lari.AI.Runtime.Agents.Infrastructure.InMemory.InMemoryAgentRegistry registry)
    {
        var budgets = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var budget = new BudgetService(budgets, ledger, usageCacheTtl: TimeSpan.Zero);
        return new Harness(new BudgetProgressService(budget, estimator, registry), budgets, ledger, budget);
    }

    private static LariBudget TokenBudget(decimal limit, string? agent = null)
        => new(Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Tokens, Limit: limit, AgentId: agent, Period: BudgetPeriod.Monthly);

    [Fact]
    public async Task AgentBudgetUsesItsAgent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var registry = new Lari.AI.Runtime.Agents.Infrastructure.InMemory.InMemoryAgentRegistry();
        var small = Agent("small", 400);
        var large = Agent("large", 40_000);
        registry.Register(small);
        registry.Register(large);
        var estimator = new AgentPreflightEstimator(options: NoAssumptions());
        var harness = Create(estimator, registry);
        await harness.Budgets.UpsertAsync(TokenBudget(5_000, large.Id.Value.ToString()), cancellationToken);

        var progress = Assert.Single((await harness.Service.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        var expected = (await estimator.EstimateAsync(large, cancellationToken))!.Tokens;
        Assert.Equal(expected, progress.EstimatedNextCallTokens);
        Assert.Equal(1, progress.AgentsInScope);
        Assert.Equal(1, progress.AgentsBlockedCount);
        Assert.True(progress.WouldBlockNextCall);
        Assert.Contains("Next call blocked", progress.BlockingReason);
    }

    [Fact]
    public async Task TenantBudgetUsesTheCheapestAgent_AndCountsBlockedAgents()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var registry = new Lari.AI.Runtime.Agents.Infrastructure.InMemory.InMemoryAgentRegistry();
        var small = Agent("small", 400);
        var medium = Agent("medium", 24_000);
        var large = Agent("large", 40_000);
        foreach (var agent in new[] { small, medium, large })
        {
            registry.Register(agent);
        }

        registry.Register(Agent("off", 100, enabled: false));
        registry.Register(Agent("cli", 100, executionKind: AgentExecutionKinds.ClaudeCode));
        var estimator = new AgentPreflightEstimator(options: NoAssumptions());
        var harness = Create(estimator, registry);
        await harness.Budgets.UpsertAsync(TokenBudget(5_000), cancellationToken);

        var progress = Assert.Single((await harness.Service.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        Assert.Equal((await estimator.EstimateAsync(small, cancellationToken))!.Tokens, progress.EstimatedNextCallTokens);
        Assert.Equal((await estimator.EstimateAsync(large, cancellationToken))!.Tokens, progress.LargestAgentEstimateTokens);
        Assert.Equal(3, progress.AgentsInScope);
        Assert.Equal(2, progress.AgentsBlockedCount);
        // The cheapest agent still fits, so the next call is not blocked: only "2 of 3 agents are blocked".
        Assert.False(progress.WouldBlockNextCall);
    }

    [Fact]
    public async Task AgentBudgetBlocksBeforeItIsBreached_WithTheReasonWordingTheRealTestScenarioMatches()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var registry = new Lari.AI.Runtime.Agents.Infrastructure.InMemory.InMemoryAgentRegistry();
        var agent = Agent("only", 4_000);
        registry.Register(agent);
        var estimator = new AgentPreflightEstimator(options: NoAssumptions());
        var harness = Create(estimator, registry);
        var estimate = (await estimator.EstimateAsync(agent, cancellationToken))!.Tokens;
        // Most of the limit is used and what remains is below the estimate: not breached, yet the next call is refused.
        var limit = estimate + 1_000;
        await harness.Budgets.UpsertAsync(TokenBudget(limit, agent.Id.Value.ToString()), cancellationToken);
        await harness.Ledger.RecordAsync(ChatRow(tokens: (int)limit - 100, agent: agent.Id.Value.ToString()), cancellationToken);

        var progress = Assert.Single((await harness.Service.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        Assert.False(progress.IsBreached);
        Assert.True(progress.WouldBlockNextCall);
        Assert.True(progress.EstimatedNextCallTokens > 0);
        Assert.Matches(@"Next call blocked: even the smallest agent in scope needs an estimated [\d,]+ tokens > remaining [\d,]+", progress.BlockingReason);
    }

    [Fact]
    public async Task HeldTokensOfAnyReplicaReduceTheRoom()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var registry = new Lari.AI.Runtime.Agents.Infrastructure.InMemory.InMemoryAgentRegistry();
        var small = Agent("small", 400);
        registry.Register(small);
        var estimator = new AgentPreflightEstimator(options: NoAssumptions());
        var harness = Create(estimator, registry);
        await harness.Budgets.UpsertAsync(TokenBudget(1_000), cancellationToken);
        var estimate = (await estimator.EstimateAsync(small, cancellationToken))!.Tokens;
        Assert.True(estimate < 1_000);
        await harness.Budget.ReserveTokensAsync("tenant-1", "user-1", null, 1_000 - estimate + 1, cancellationToken);

        var progress = Assert.Single((await harness.Service.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        Assert.Equal(1_000 - estimate + 1, progress.HeldTokens);
        Assert.True(progress.WouldBlockNextCall);
    }

    [Fact]
    public async Task EstimateSurvivesANewServiceInstance()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var registry = new Lari.AI.Runtime.Agents.Infrastructure.InMemory.InMemoryAgentRegistry();
        registry.Register(Agent("small", 400));
        var first = Create(new AgentPreflightEstimator(), registry);
        await first.Budgets.UpsertAsync(TokenBudget(100_000), cancellationToken);
        var before = Assert.Single((await first.Service.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        // A restarted host, or another replica: a new service over the same definitions and budgets says the same.
        var second = new BudgetProgressService(new BudgetService(first.Budgets, first.Ledger), new AgentPreflightEstimator(), registry);
        var after = Assert.Single((await second.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        Assert.NotNull(before.EstimatedNextCallTokens);
        Assert.Equal(before.EstimatedNextCallTokens, after.EstimatedNextCallTokens);
        Assert.Equal(before.WouldBlockNextCall, after.WouldBlockNextCall);
    }

    [Fact]
    public async Task ACallDoesNotChangeTheEstimate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var registry = new Lari.AI.Runtime.Agents.Infrastructure.InMemory.InMemoryAgentRegistry();
        registry.Register(Agent("small", 400));
        var harness = Create(new AgentPreflightEstimator(), registry);
        await harness.Budgets.UpsertAsync(TokenBudget(100_000), cancellationToken);
        var before = Assert.Single((await harness.Service.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        var hold = await harness.Budget.ReserveTokensAsync("tenant-1", "user-1", null, 77, cancellationToken);
        await harness.Budget.ReleaseReservationAsync(hold, cancellationToken);
        var after = Assert.Single((await harness.Service.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        Assert.Equal(before.EstimatedNextCallTokens, after.EstimatedNextCallTokens);
    }

    [Fact]
    public async Task NoEstimateWithoutAnAgentInScope_AndAnExceededBudgetStillBlocks()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var harness = Create(new AgentPreflightEstimator(), new Lari.AI.Runtime.Agents.Infrastructure.InMemory.InMemoryAgentRegistry());
        await harness.Budgets.UpsertAsync(TokenBudget(100), cancellationToken);
        await harness.Ledger.RecordAsync(ChatRow(tokens: 110), cancellationToken);

        var progress = Assert.Single((await harness.Service.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        Assert.Null(progress.EstimatedNextCallTokens);
        Assert.Equal(0, progress.AgentsInScope);
        Assert.True(progress.IsBreached);
        Assert.True(progress.WouldBlockNextCall);
        Assert.Contains("Budget used up", progress.BlockingReason);
    }

    [Fact]
    public async Task CurrencyBudgetsGetAUsdEstimateOnlyWhenTheModelHasAPrice()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var registry = new Lari.AI.Runtime.Agents.Infrastructure.InMemory.InMemoryAgentRegistry();
        registry.Register(Agent("small", 400, maxOutput: 100));
        var pricing = new ModelPricing("model-x", PricePer1MInput: 10_000m, PricePer1MOutput: 20_000m, Currency: "USD");
        var priced = new AgentPreflightEstimator(options: NoAssumptions(), pricing: new FixedPricing(pricing));
        var unpriced = new AgentPreflightEstimator(options: NoAssumptions(), pricing: new FixedPricing(null));
        var budget = new LariBudget(Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Currency, Limit: 1m, Period: BudgetPeriod.Monthly);

        var withPrice = Create(priced, registry);
        await withPrice.Budgets.UpsertAsync(budget, cancellationToken);
        var currency = Assert.Single((await withPrice.Service.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        Assert.NotNull(currency.EstimatedNextCallUsd);
        Assert.True(currency.EstimatedNextCallUsd > 0m);
        Assert.Null(currency.EstimatedNextCallTokens);

        var withoutPrice = Create(unpriced, registry);
        await withoutPrice.Budgets.UpsertAsync(budget, cancellationToken);
        var none = Assert.Single((await withoutPrice.Service.GetReportAsync("tenant-1", cancellationToken)).Budgets);
        Assert.Null(none.EstimatedNextCallUsd);
        Assert.False(none.WouldBlockNextCall);
    }

    [Fact]
    public async Task SmallCurrencyAmounts_AreNotShownAsZero()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var registry = new Lari.AI.Runtime.Agents.Infrastructure.InMemory.InMemoryAgentRegistry();
        registry.Register(Agent("small", 400, maxOutput: 100));
        var pricing = new ModelPricing("model-x", PricePer1MInput: 10m, PricePer1MOutput: 20m, Currency: "USD");
        var service = Create(new AgentPreflightEstimator(options: NoAssumptions(), pricing: new FixedPricing(pricing)), registry);
        await service.Budgets.UpsertAsync(
            new LariBudget(Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Currency, Limit: 0.0005m, Period: BudgetPeriod.Monthly),
            cancellationToken);

        var progress = Assert.Single((await service.Service.GetReportAsync("tenant-1", cancellationToken)).Budgets);

        Assert.True(progress.WouldBlockNextCall);
        Assert.Contains("remaining 0.0005 ", progress.BlockingReason, StringComparison.Ordinal);
        Assert.Contains("limit 0.0005)", progress.BlockingReason, StringComparison.Ordinal);
    }

    [Fact]
    public void NoLastObservedValueRemains()
    {
        var members = typeof(BudgetService).GetMembers(
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
            | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly);

        Assert.DoesNotContain(members, member => member.Name.Contains("Estimate", StringComparison.OrdinalIgnoreCase));
        Assert.Null(typeof(Lari.AI.Core.Billing.Ports.IBudgetService).GetMethod("GetLastPreflightEstimate"));
    }
}
