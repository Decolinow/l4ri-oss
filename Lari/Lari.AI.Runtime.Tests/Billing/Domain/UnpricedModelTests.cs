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
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

/// <summary>A model without a price is never free: visible in the usage text, the session and the log, optionally blocked.</summary>
public sealed class UnpricedModelTests
{
    private sealed class Harness
    {
        public required InMemoryAgentRuntime Runtime { get; init; }
        public required AgentDefinition Agent { get; init; }
        public required InMemoryEmbeddingUsageStore Ledger { get; init; }
        public required InMemoryChatStore Sessions { get; init; }
        public required Guid SessionId { get; init; }
        public required Mock<IChatClient> Client { get; init; }
        public required List<string> Warnings { get; init; }
    }

    private static async Task<Harness> Create(string model, UnpricedModelPolicy policy, bool costBudget)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessions = new InMemoryChatStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);
        var sessionId = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow), cancellationToken: cancellationToken);

        var budgetStore = new InMemoryBudgetStore();
        if (costBudget)
        {
            await budgetStore.UpsertAsync(new LariBudget(
                Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Currency, Limit: 100m, Period: BudgetPeriod.Monthly), cancellationToken);
        }
        var budgetService = new BudgetService(budgetStore, new InMemoryEmbeddingUsageStore());

        var pricing = new Mock<IPricingService>();
        pricing
            .Setup(p => p.GetPricingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ModelPricing?)null);

        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => Stream(model));
        client
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), model));

        var warnings = new List<string>();
        var logger = new WarningLogger(warnings);

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            sessionStore: sessions,
            pricingService: pricing.Object,
            budgetService: budgetService,
            ledgerWriter: UsageLedgerWriter.Over(ledger),
            logger: logger,
            billingOptions: new BillingOptions(policy));
        return new Harness { Runtime = runtime, Agent = agent, Ledger = ledger, Sessions = sessions, SessionId = sessionId, Client = client, Warnings = warnings };
    }

    private static Task<List<AgentRunEvent>> Run(Harness h)
        => h.Runtime.RunAsync(
                new AgentRunRequest(h.Agent.Id, "Hello") { TenantId = "tenant-1", UserId = "user-1", SessionId = h.SessionId.ToString() },
                cancellationToken: TestContext.Current.CancellationToken)
            .ToListAsync(cancellationToken: TestContext.Current.CancellationToken).AsTask();

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(string model)
    {
        yield return new ChatResponseUpdate { ModelId = model, Contents = { new TextContent("Hello") } };
        yield return new ChatResponseUpdate { Contents = { new UsageContent(new UsageDetails { InputTokenCount = 30, OutputTokenCount = 20 }) } };
        await Task.Yield();
    }

    private sealed class WarningLogger(List<string> warnings) : ILogger<InMemoryAgentRuntime>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) warnings.Add(formatter(state, exception));
        }
    }

    [Fact]
    public async Task AnUnpricedCallIsRecordedWithoutACostShowsUnpricedAndWarnsOncePerModel()
    {
        var model = "unpriced-" + Guid.NewGuid().ToString("N");
        var h = await Create(model, UnpricedModelPolicy.Warn, costBudget: false);

        var first = await Run(h);
        var second = await Run(h);

        Assert.All(new[] { first, second }, events =>
            Assert.EndsWith("Cost: unpriced", events.Single(e => e.Type == AgentRunEventType.UsageRecorded).Message));
        var records = await h.Ledger.ListAsync("tenant-1", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, records.Count);
        Assert.All(records, record => Assert.Null(record.Cost));
        Assert.Single(h.Warnings, w => w.Contains(model) && w.Contains("no price"));
    }

    [Fact]
    public async Task TheSessionCountsUnpricedCallsSoItsCostIsAKnownLowerBound()
    {
        var model = "unpriced-" + Guid.NewGuid().ToString("N");
        var h = await Create(model, UnpricedModelPolicy.Warn, costBudget: false);

        await Run(h);
        await Run(h);

        ChatSession? session = null;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            session = await h.Sessions.GetAsync(h.SessionId, "tenant-1", TestContext.Current.CancellationToken);
            if (session!.ModelUsage.Values.Sum(usage => usage.UnpricedCalls) == 2) break;
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        var usage = Assert.Single(session!.ModelUsage.Values);
        Assert.Equal(2, usage.UnpricedCalls);
        Assert.Equal(0m, usage.Cost);
        Assert.Equal(100, usage.Tokens.TotalTokens);
    }

    [Fact]
    public async Task BlockWithACostBudgetStopsTheCallBeforeItIsSent()
    {
        var h = await Create("unpriced-" + Guid.NewGuid().ToString("N"), UnpricedModelPolicy.Block, costBudget: true);

        var events = await Run(h);

        var exceeded = events.Single(e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.Contains("has no price", exceeded.Message);
        h.Client.Verify(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(await h.Ledger.ListAsync("tenant-1", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BlockWithoutACostBudgetLetsTheCallProceed()
    {
        var h = await Create("unpriced-" + Guid.NewGuid().ToString("N"), UnpricedModelPolicy.Block, costBudget: false);

        var events = await Run(h);

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.Single(await h.Ledger.ListAsync("tenant-1", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WarnAlwaysProceedsEvenWithACostBudget()
    {
        var h = await Create("unpriced-" + Guid.NewGuid().ToString("N"), UnpricedModelPolicy.Warn, costBudget: true);

        var events = await Run(h);

        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.Single(await h.Ledger.ListAsync("tenant-1", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ThePolicyIsReadFromLariBillingAndDefaultsToWarn()
    {
        var configured = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Lari:Billing:UnpricedModelPolicy"] = "block" }).Build();

        Assert.Equal(UnpricedModelPolicy.Block, BillingOptions.FromConfiguration(configured).UnpricedModelPolicy);
        Assert.Equal(UnpricedModelPolicy.Warn, BillingOptions.FromConfiguration(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()).UnpricedModelPolicy);
    }

    [Fact]
    public void ModelUsageSumsKeepTheUnpricedCalls()
    {
        var sum = new ModelUsage("p", "m", new TokenUsage(1, 1), 1m, 2) + new ModelUsage("p", "m", new TokenUsage(1, 1), 0m, 3);

        Assert.Equal(5, sum.UnpricedCalls);
    }
}
