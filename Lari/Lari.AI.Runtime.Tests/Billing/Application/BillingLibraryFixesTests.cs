using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Application;

public sealed class BillingLibraryFixesTests
{
    private const string Tenant = "t1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PricingCatalog Catalog() => new([PricingCatalog.Parse("""
        {
          "schemaVersion": 1, "provider": "acme", "asOf": "2026-11-01", "currency": "USD",
          "sources": ["https://example.com"],
          "entries": [
            { "id": "claude-x", "displayName": "X", "kind": "chat", "status": "verified",
              "prices": { "per_1m_input_tokens": 1, "per_1m_output_tokens": 2 }, "sourceUrl": "https://example.com" },
            { "id": "claude-y-20250101", "displayName": "Y", "kind": "chat", "status": "verified",
              "prices": { "per_1m_input_tokens": 5, "per_1m_output_tokens": 6 }, "sourceUrl": "https://example.com" }
          ]
        }
        """)]);

    [Theory]
    [InlineData("claude-x-20251001")]
    [InlineData("claude-x-2025-10-01")]
    [InlineData("claude-x@20251001")]
    [InlineData("us.claude-x")]
    [InlineData("eu.claude-x-20251001")]
    [InlineData("CLAUDE-X")]
    public void CatalogMatchesDatedAndRegionalVariantsOfABaseEntry(string modelId)
    {
        var entry = Catalog().Find("acme", modelId);

        Assert.Equal("claude-x", entry!.Id);
    }

    [Theory]
    [InlineData("claude-z")]
    [InlineData("claude-x-preview")]
    [InlineData("global.claude-x")]
    [InlineData("20251001")]
    public void CatalogKeepsUnknownIdsUnknown(string modelId)
        => Assert.Null(Catalog().Find("acme", modelId));

    [Fact]
    public void CatalogPrefersTheExactIdOverAStrippedOne()
        => Assert.Equal(5m, Catalog().GetModelPricing("acme", "claude-y-20250101")!.PricePer1MInput);

    [Fact]
    public void MoneyBudgetsAcceptOnlyTheCatalogCurrency()
    {
        Assert.Null(BudgetCurrencyPolicy.Validate("USD"));
        Assert.Null(BudgetCurrencyPolicy.Validate(" usd "));
        Assert.NotNull(BudgetCurrencyPolicy.Validate("EUR"));
        Assert.NotNull(BudgetCurrencyPolicy.Validate(null));
    }

    [Theory]
    [InlineData(null, 2000, 2000)]
    [InlineData(500, 2000, 500)]
    [InlineData(8000, 2000, 8000)]
    public void BudgetHoldsCountTheAgentLimitOrTheReservedOutput(int? agentLimit, int reserved, int expected)
        => Assert.Equal(expected, InMemoryAgentRuntime.ResolveHoldOutputTokens(agentLimit, reserved));

    [Fact]
    public async Task AgentIdsAreComparedWithoutCaseForChatRowsAndGenerationsAlike()
    {
        var now = new DateTimeOffset(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);
        var budgets = new InMemoryBudgetStore();
        var generations = new InMemoryGenerationUsageStore();
        await budgets.UpsertAsync(
            new LariBudget(Guid.NewGuid(), Tenant, LimitType: BudgetLimitType.Currency, Limit: 100, AgentId: "agent-ab", Period: BudgetPeriod.Monthly), Ct);
        await generations.RecordAsync(
            new GenerationUsageRecord(
                Guid.NewGuid(), Tenant, new GenerationUsageLineItem("image:per_image", "fal", 1m, 3m, 3m),
                "u1", null, now, AgentId: "AGENT-AB"), Ct);
        var service = new BudgetService(budgets, null, generations, usageCacheTtl: TimeSpan.Zero, clock: new FixedClock(now));

        var status = (await service.GetStatusesAsync(Tenant, Ct)).Single();

        Assert.Equal(3m, status.CurrentUsage);
    }

    [Fact]
    public async Task AFailingProviderTableIsFetchedOnceAndTheFailureIsRemembered()
    {
        var provider = new FailingProvider();
        var clock = new FixedClock(DateTimeOffset.Parse("2026-12-15T10:00:00Z"));
        var service = new PricingService([provider], catalog: Catalog(), failureBackoff: TimeSpan.FromMinutes(2), timeProvider: clock);

        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(1m, (await service.GetPricingAsync("acme", "claude-x", Ct))!.PricePer1MInput);
        }

        Assert.Equal(1, provider.Fetches);

        clock.Advance(TimeSpan.FromMinutes(3));
        await service.GetPricingAsync("acme", "claude-x", Ct);
        Assert.Equal(2, provider.Fetches);
    }

    [Fact]
    public async Task ConcurrentResolutionsShareOneFetchPerProvider()
    {
        var provider = new SlowProvider();
        var service = new PricingService([provider], catalog: Catalog());

        var tasks = Enumerable.Range(0, 20).Select(_ => service.GetPricingAsync("acme", "claude-x", Ct)).ToArray();
        await Task.Delay(100, Ct);
        provider.Release.SetResult();
        await Task.WhenAll(tasks);

        Assert.Equal(1, provider.Fetches);
    }

    private sealed class FailingProvider : IPricingProvider
    {
        public string ProviderName => "acme";
        public int Fetches;

        public Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult<ModelPricing?>(null);

        public Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Fetches);
            throw new InvalidOperationException("provider is down");
        }
    }

    private sealed class SlowProvider : IPricingProvider
    {
        public string ProviderName => "acme";
        public int Fetches;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult<ModelPricing?>(null);

        public async Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Fetches);
            await Release.Task;
            return [new ModelPricing("claude-x", 1, 2)];
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now = _now.Add(amount);
    }
}
