using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

/// <summary>Cache tokens in token budgets, the usage text and the analytics report.</summary>
public sealed class CacheTokenAccountingTests
{
    [Fact]
    public void TotalTokensIsUnchangedAndProcessedTokensCountCacheReadsAtTheirReducedWeight()
    {
        var usage = new TokenUsage(50, 50, CacheReadTokens: 900, CacheWriteTokens: 25);

        Assert.Equal(100, usage.TotalTokens);
        Assert.Equal(975, usage.BillableInputTokens);
        // Cache reads weigh 0.1 by default (900 -> 90); cache writes and normal tokens count in full.
        Assert.Equal(TokenBudgetWeights.DefaultCacheReadWeight, TokenBudgetWeights.CacheReadWeight);
        Assert.Equal(50 + 50 + 25 + 90, usage.TotalProcessedTokens);
        Assert.Equal(100, new TokenUsage(50, 50).TotalProcessedTokens);
    }

    [Fact]
    public void ACacheReadNeverRoundsDownToNothing()
    {
        Assert.Equal(1, new TokenUsage(0, 0, CacheReadTokens: 1).TotalProcessedTokens);
        Assert.Equal(0, TokenBudgetWeights.WeightedCacheRead(0));
    }

    [Fact]
    public void TheWeightComesFromTheBillingConfigurationAndIsValidated()
    {
        static BillingOptions Read(string? value) => BillingOptions.FromConfiguration(
            new ConfigurationBuilder()
                .AddInMemoryCollection(value is null ? [] : new Dictionary<string, string?> { ["Lari:Billing:CacheReadTokenWeight"] = value })
                .Build());

        Assert.Equal(0.1m, Read(null).CacheReadTokenWeight);
        Assert.Equal(0.5m, Read("0.5").CacheReadTokenWeight);
        Assert.Throws<InvalidOperationException>(() => Read("1.5"));
        Assert.Throws<InvalidOperationException>(() => Read("cheap"));
        Assert.Throws<ArgumentOutOfRangeException>(() => TokenBudgetWeights.Configure(-0.1m));
    }

    [Fact]
    public async Task AConversationTokenBudgetCountsCacheReadsAtTheirReducedWeight()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (runtime, agent, ledger, sessionId) = await Create(
            Stream(new UsageDetails { InputTokenCount = 50, OutputTokenCount = 50, CachedInputTokenCount = 9_950 }),
            conversationLimit: 1000);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", SessionId = sessionId.ToString() },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        // Input plus output alone is 100 tokens, far below the limit; with the cache reads at a tenth the count is 1,095.
        Assert.Contains(events, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: cancellationToken));
    }

    [Fact]
    public async Task ACachedCallWithinTheLimitStillPasses()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (runtime, agent, _, sessionId) = await Create(
            Stream(new UsageDetails { InputTokenCount = 50, OutputTokenCount = 50, CachedInputTokenCount = 8_000 }),
            conversationLimit: 1000);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", SessionId = sessionId.ToString() },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.BudgetExceeded);
    }

    [Fact]
    public async Task TheUsageTextShowsCacheWriteAndThinkingInTheDocumentedOrder()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var usage = new UsageDetails
        {
            InputTokenCount = 50,
            OutputTokenCount = 40,
            CachedInputTokenCount = 100,
            ReasoningTokenCount = 5,
            AdditionalCounts = new AdditionalPropertiesDictionary<long> { ["cache_write_input_tokens"] = 20 }
        };
        var (runtime, agent, _, sessionId) = await Create(Stream(usage), conversationLimit: null);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", SessionId = sessionId.ToString() },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        var message = events.Single(e => e.Type == AgentRunEventType.UsageRecorded).Message;
        Assert.Equal("Input: 50 | Output: 40 | Cache read: 100 | Cache write: 20 | Thinking: 5", message);
    }

    [Fact]
    public async Task TheUsageEventCarriesTheCacheReadWeightAndTheBudgetTokens()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (runtime, agent, _, sessionId) = await Create(
            Stream(new UsageDetails { InputTokenCount = 50, OutputTokenCount = 50, CachedInputTokenCount = 1_000 }),
            conversationLimit: null);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", SessionId = sessionId.ToString() },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        var data = Assert.IsType<LariUsageRecorded>(events.Single(e => e.Type == AgentRunEventType.UsageRecorded).Data);
        Assert.Equal(TokenBudgetWeights.CacheReadWeight, data.CacheReadWeight);
        Assert.Equal(50 + 50 + (int)(1_000 * TokenBudgetWeights.CacheReadWeight), data.BudgetTokens);
    }

    [Fact]
    public async Task TheUsageEventHasNoCacheReadWeightWhenNothingWasReadFromTheCache()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (runtime, agent, _, sessionId) = await Create(
            Stream(new UsageDetails { InputTokenCount = 50, OutputTokenCount = 50 }), conversationLimit: null);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", SessionId = sessionId.ToString() },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        var data = Assert.IsType<LariUsageRecorded>(events.Single(e => e.Type == AgentRunEventType.UsageRecorded).Data);
        Assert.Null(data.CacheReadWeight);
        Assert.Equal(100, data.BudgetTokens);
    }

    [Fact]
    public async Task TheReportReturnsCacheTotalsPerModelAgentExecutionAndDay()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessions = new InMemoryChatStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var agentId = AgentId.Create();
        var sessionId = Guid.NewGuid();
        var usage = new TokenUsage(100, 20, CacheReadTokens: 300, CacheWriteTokens: 40);
        await sessions.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow.AddDays(-1), "user-1")
        {
            DefaultAgentId = agentId,
            TotalUsage = usage,
            TotalCost = 1m,
            ModelUsage = { ["anthropic|claude-haiku-5-5"] = new ModelUsage("anthropic", "claude-haiku-5-5", usage, 1m) }
        }, cancellationToken: cancellationToken);
        foreach (var (read, write) in new[] { (100, 10), (200, 30) })
        {
            await ledger.RecordAsync(new EmbeddingUsageRecord(
                Guid.NewGuid(), "tenant-1", EmbeddingUsagePurpose.ChatCompletion, Tokens: 60,
                SessionId: sessionId.ToString(), AgentId: agentId.Value.ToString(), ModuleName: "anthropic",
                Model: "claude-haiku-5-5", Cost: 0.5m, Timestamp: DateTimeOffset.UtcNow.AddDays(-1),
                InputTokens: 50, OutputTokens: 10, CacheReadTokens: read, CacheWriteTokens: write), cancellationToken);
        }
        var service = new UsageAnalyticsService(sessions, ledger);

        var report = await service.GetReportAsync("tenant-1", DateTimeOffset.UtcNow.AddDays(-7), DateTimeOffset.UtcNow, cancellationToken);

        var model = Assert.Single(report.ByModel);
        Assert.Equal((300, 40), (model.CacheReadTokens, model.CacheWriteTokens));
        var agent = Assert.Single(report.ByAgent);
        Assert.Equal((300, 40), (agent.CacheReadTokens, agent.CacheWriteTokens));
        var execution = Assert.Single(report.ByExecution);
        Assert.Equal((300, 40), (execution.CacheReadTokens, execution.CacheWriteTokens));
        var day = Assert.Single(report.DailyBuckets);
        Assert.Equal((300, 40), (day.CacheReadTokens, day.CacheWriteTokens));
        // The existing members keep their meaning.
        Assert.Equal(120, agent.TotalTokens);
    }

    [Fact]
    public void ReportsBuiltWithoutCacheFieldsDefaultToZero()
    {
        var model = new ModelUsageSummary("p", "m", 10, 1m);
        var day = new UsageDailyBucket(DateOnly.FromDateTime(DateTime.UtcNow), 1, 10, 1m);

        Assert.Equal(0, model.CacheReadTokens + model.CacheWriteTokens + day.CacheReadTokens + day.CacheWriteTokens);
    }

    [Fact]
    public void TheWeightOfAModelIsItsCacheReadPriceOverItsInputPrice()
    {
        Assert.Equal(0.25m, TokenBudgetWeights.WeightFor(new ModelPricing("m", 4m, 20m, PricePer1MCacheRead: 1m)));
        Assert.Equal(0m, TokenBudgetWeights.WeightFor(new ModelPricing("m", 4m, 20m, PricePer1MCacheRead: 0m)));
        Assert.Equal(1m, TokenBudgetWeights.WeightFor(new ModelPricing("m", 4m, 20m, PricePer1MCacheRead: 8m)));
        Assert.Null(TokenBudgetWeights.WeightFor(new ModelPricing("m", 4m, 20m)));
        Assert.Null(TokenBudgetWeights.WeightFor(new ModelPricing("m", 0m, 20m, PricePer1MCacheRead: 1m)));
        Assert.Null(TokenBudgetWeights.WeightFor(null));

        var usage = new TokenUsage(50, 50, CacheReadTokens: 1000);
        Assert.Equal(100 + 250, usage.ProcessedTokens(0.25m));
        Assert.Equal(usage.TotalProcessedTokens, usage.ProcessedTokens(null));
    }

    [Fact]
    public async Task AModelWithACacheReadPriceCountsItsCacheReadsAtItsOwnWeightInsteadOfTheDefault()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var cheap = new Mock<IPricingService>();
        cheap.Setup(p => p.GetPricingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModelPricing("model-alpha", 10m, 30m, PricePer1MCacheRead: 0.1m));
        var noCachePrice = new Mock<IPricingService>();
        noCachePrice.Setup(p => p.GetPricingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModelPricing("model-alpha", 10m, 30m));

        // 9,950 cache reads: at the default 0.1 the call counts 1,095 (over 1,000); at the model's 0.01 it counts 200.
        var (cheapRuntime, cheapAgent, _, cheapSession) = await Create(
            Stream(new UsageDetails { InputTokenCount = 50, OutputTokenCount = 50, CachedInputTokenCount = 9_950 }), 1000, cheap.Object);
        var (defaultRuntime, defaultAgent, _, defaultSession) = await Create(
            Stream(new UsageDetails { InputTokenCount = 50, OutputTokenCount = 50, CachedInputTokenCount = 9_950 }), 1000, noCachePrice.Object);

        var cheapEvents = await cheapRuntime.RunAsync(
                new AgentRunRequest(cheapAgent.Id, "Hello") { TenantId = "tenant-1", SessionId = cheapSession.ToString() },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);
        var defaultEvents = await defaultRuntime.RunAsync(
                new AgentRunRequest(defaultAgent.Id, "Hello") { TenantId = "tenant-1", SessionId = defaultSession.ToString() },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        Assert.DoesNotContain(cheapEvents, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.Contains(defaultEvents, e => e.Type == AgentRunEventType.BudgetExceeded);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(UsageDetails usage)
    {
        yield return new ChatResponseUpdate { ModelId = "model-alpha", Contents = { new TextContent("Hello") } };
        yield return new ChatResponseUpdate { Contents = { new UsageContent(usage) } };
        await Task.Yield();
    }

    private static async Task<(InMemoryAgentRuntime Runtime, AgentDefinition Agent, InMemoryEmbeddingUsageStore Ledger, Guid SessionId)>
        Create(IAsyncEnumerable<ChatResponseUpdate> stream, int? conversationLimit, IPricingService? pricing = null)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);
        var sessionId = Guid.NewGuid();
        await sessionStore.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow), cancellationToken: cancellationToken);

        BudgetService? budgetService = null;
        if (conversationLimit is { } limit)
        {
            var budgetStore = new InMemoryBudgetStore();
            await budgetStore.UpsertAsync(new LariBudget(
                Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Tokens, Limit: 1_000_000,
                MaxTokensPerConversation: limit, Period: BudgetPeriod.Monthly), cancellationToken);
            budgetService = new BudgetService(budgetStore, new InMemoryEmbeddingUsageStore());
        }

        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => stream);
        client
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            sessionStore: sessionStore,
            budgetService: budgetService,
            pricingService: pricing,
            ledgerWriter: UsageLedgerWriter.Over(ledger));
        return (runtime, agent, ledger, sessionId);
    }
}
