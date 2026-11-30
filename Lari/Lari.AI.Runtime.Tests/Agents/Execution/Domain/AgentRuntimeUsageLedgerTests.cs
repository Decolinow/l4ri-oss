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
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// Cost-tracking redesign: usage is now recorded into an append-only
/// ledger (<see cref="EmbeddingUsageRecord"/> with
/// <see cref="EmbeddingUsagePurpose.ChatCompletion"/>) — a plain insert with
/// no shared mutable document, so it does not contend regardless of how many
/// agents/runs commit concurrently against the same session. The
/// <see cref="ChatSession"/>'s aggregate fields become a best-effort,
/// fire-and-forget-updated cache used only for the budget projection.
/// </summary>
public sealed class AgentRuntimeUsageLedgerTests
{
    [Fact]
    public async Task RunAsync_WritesAChatCompletionLedgerEntryWithTokenBreakdownAndCost()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);

        var sessionId = Guid.NewGuid();
        await sessionStore.UpsertAsync(
            new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow),
            cancellationToken: cancellationToken);

        var mockClient = new Mock<IChatClient>();
        mockClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => StreamWithUsage(30, 20));
        mockClient
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockClient.Object),
            sessionStore: sessionStore,
            ledgerWriter: UsageLedgerWriter.Over(ledger));

        var runId = Guid.CreateVersion7();
        await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello")
                {
                    TenantId = "tenant-1",
                    SessionId = sessionId.ToString(),
                    UserId = "user-1",
                    RunId = runId
                },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        var records = await ledger.ListAsync("tenant-1", cancellationToken: cancellationToken);
        var record = Assert.Single(records);
        Assert.Equal(EmbeddingUsagePurpose.ChatCompletion, record.Purpose);
        Assert.Equal(30, record.InputTokens);
        Assert.Equal(20, record.OutputTokens);
        Assert.Equal(50, record.Tokens);
        Assert.Equal(sessionId.ToString(), record.SessionId);
        Assert.Equal(runId.ToString(), record.RunId);
        Assert.Equal(agent.Id.Value.ToString(), record.AgentId);
        Assert.Equal("TestAgent", record.AgentName);
        Assert.Equal("user-1", record.UserId);
        Assert.Equal("mock-provider", record.ModuleName);
        Assert.Equal("model-alpha", record.Model);
    }

    [Fact]
    public async Task RunAsync_WhenBudgetBreached_StillWritesTheLedgerEntryButNotTheSessionCache()
    {
        // The ledger records what actually happened (a real LLM call that cost
        // real money) even for a run that gets rejected going forward — that's
        // the correct behavior for billing/audit. Only the live session cache
        // (used for the next call's budget projection) is left untouched.
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var budgetStore = new InMemoryBudgetStore();
        var embeddingStore = new InMemoryEmbeddingUsageStore();
        var budgetService = new BudgetService(budgetStore, embeddingStore);
        var runStore = new InMemoryRunStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);

        await budgetStore.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 1000,
                MaxTokensPerConversation: 50,
                Period: BudgetPeriod.Monthly),
            cancellationToken);

        var sessionId = Guid.NewGuid();
        await sessionStore.UpsertAsync(
            new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow),
            cancellationToken: cancellationToken);

        var mockClient = new Mock<IChatClient>();
        mockClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => StreamWithUsage(40, 30));
        mockClient
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockClient.Object),
            sessionStore: sessionStore,
            runStore: runStore,
            budgetService: budgetService,
            ledgerWriter: UsageLedgerWriter.Over(ledger));

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello")
                {
                    TenantId = "tenant-1",
                    SessionId = sessionId.ToString()
                },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        Assert.Contains(events, e => e.Type == AgentRunEventType.BudgetExceeded);

        // The 70-token call was still recorded in the ledger...
        var records = await ledger.ListAsync("tenant-1", cancellationToken: cancellationToken);
        var record = Assert.Single(records);
        Assert.Equal(70, record.Tokens);

        // ...but the session's live cache, used for the next call's budget
        // projection, was never touched (no compensation needed, since the
        // decision happens before the cache is updated).
        var session = await sessionStore.GetAsync(sessionId, "tenant-1", cancellationToken);
        Assert.Equal(0, session!.TotalUsage.TotalTokens);
    }

    [Fact]
    public async Task RunAsync_ManyConcurrentRunsOnTheSameSession_EachWriteTheirOwnLedgerEntryWithoutContention()
    {
        // Simulates several agents/runs committing usage against the SAME
        // session at once — the scenario that used to serialize on the
        // ChatSession document's atomic $inc. Ledger writes have no shared
        // document, so none of this should throw or lose an entry.
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);

        var sessionId = Guid.NewGuid();
        await sessionStore.UpsertAsync(
            new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow),
            cancellationToken: cancellationToken);

        var mockClient = new Mock<IChatClient>();
        mockClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => StreamWithUsage(10, 5));
        mockClient
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockClient.Object),
            sessionStore: sessionStore,
            ledgerWriter: UsageLedgerWriter.Over(ledger));

        const int concurrentRuns = 20;
        var tasks = Enumerable.Range(0, concurrentRuns).Select(_ => runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", SessionId = sessionId.ToString() },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken)
            .AsTask());

        await Task.WhenAll(tasks);

        var records = await ledger.ListAsync("tenant-1", limit: concurrentRuns * 2, cancellationToken: cancellationToken);
        Assert.Equal(concurrentRuns, records.Count);
        Assert.All(records, r => Assert.Equal(15, r.Tokens));
    }

    [Fact]
    public async Task RunAsync_RecordsTheAgentsModelNotTheClientsDefault()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt") with { ModelId = "agent-model" };
        registry.Register(agent);
        var pricing = new Mock<IPricingService>();
        pricing
            .Setup(p => p.GetPricingAsync("mock-provider", "agent-model", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModelPricing("agent-model", PricePer1MInput: 1m, PricePer1MOutput: 2m));

        var runtime = CreateRuntime(registry, ledger, pricing.Object, _ => StreamWithUsage(30, 20));

        await RunOnceAsync(runtime, agent, cancellationToken);

        var record = Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: cancellationToken));
        Assert.Equal("agent-model", record.Model);
        Assert.NotNull(record.Cost);
    }

    [Fact]
    public async Task RunAsync_PrefersTheModelIdReportedByTheResponse()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt") with { ModelId = "agent-model" };
        registry.Register(agent);

        var runtime = CreateRuntime(registry, ledger, pricing: null, _ => StreamWithUsage(30, 20, "served-model"));

        await RunOnceAsync(runtime, agent, cancellationToken);

        var record = Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: cancellationToken));
        Assert.Equal("served-model", record.Model);
    }

    private static InMemoryAgentRuntime CreateRuntime(
        InMemoryAgentRegistry registry,
        IEmbeddingUsageStore ledger,
        IPricingService? pricing,
        Func<int, IAsyncEnumerable<ChatResponseUpdate>> stream)
    {
        var mockClient = new Mock<IChatClient>();
        mockClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => stream(0));
        mockClient
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "default-model"));

        return new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockClient.Object),
            ledgerWriter: UsageLedgerWriter.Over(ledger),
            pricingService: pricing);
    }

    private static async Task RunOnceAsync(InMemoryAgentRuntime runtime, AgentDefinition agent, CancellationToken cancellationToken)
        => await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", UserId = "user-1" },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

    [Fact]
    public async Task RunAsync_WhenCancelledAfterTheLastChunk_StillWritesTheLedgerRow()
    {
        using var cts = new CancellationTokenSource();
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);
        var runtime = CreateRuntime(registry, ledger, pricing: null, _ => StreamThenCancel(cts, 30, 20));

        try
        {
            await runtime.RunAsync(
                    new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", UserId = "user-1" },
                    cancellationToken: cts.Token)
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The caller cancelled; the provider call it already paid for must still be on the ledger.
        }

        var record = Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(30, record.InputTokens);
        Assert.Equal(20, record.OutputTokens);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamThenCancel(CancellationTokenSource cts, int input, int output)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent("Hello!") } };
        yield return new ChatResponseUpdate
        {
            Contents = { new UsageContent(new UsageDetails { InputTokenCount = input, OutputTokenCount = output }) }
        };
        await cts.CancelAsync();
    }

    [Fact]
    public async Task RunAsync_KeepsTheTokenHoldUntilTheLedgerRowIsWritten()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
        var order = new List<string>();
        var ledger = new OrderRecordingUsageStore(new InMemoryEmbeddingUsageStore(), order);
        var budgetService = new OrderRecordingBudgetService(
            new BudgetService(new InMemoryBudgetStore()), order);
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);

        var mockClient = new Mock<IChatClient>();
        mockClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => StreamWithUsage(30, 20));
        mockClient
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockClient.Object),
            sessionStore: sessionStore,
            budgetService: budgetService,
            ledgerWriter: UsageLedgerWriter.Over(ledger));

        await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", UserId = "user-1" },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        Assert.Equal(["ledger", "release"], order);
    }

    [Fact]
    public async Task RunAsync_ReleasesTheTokenHoldWhenTheModelStreamThrows()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        var budgetService = new BudgetService(budgetStore);
        await budgetStore.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 100_000,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);

        var mockClient = new Mock<IChatClient>();
        mockClient
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => ThrowingStream());
        mockClient
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(mockClient.Object),
            sessionStore: sessionStore,
            budgetService: budgetService);

        try
        {
            await runtime.RunAsync(
                    new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", UserId = "user-1" },
                    cancellationToken: cancellationToken)
                .ToListAsync(cancellationToken: cancellationToken);
        }
        catch (InvalidOperationException)
        {
            // The runtime may surface the provider failure or end the run as failed; either way the hold must be gone.
        }

        // A leaked hold would leave less than the whole budget available.
        var reservation = await budgetService.ReserveTokensAsync("tenant-1", "user-1", null, 100_000, cancellationToken);
        await budgetService.ReleaseReservationAsync(reservation, cancellationToken);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ThrowingStream()
    {
        await Task.Yield();
        throw new InvalidOperationException("provider failure");
#pragma warning disable CS0162 // Unreachable code detected
        yield break;
#pragma warning restore CS0162
    }

    private sealed class OrderRecordingUsageStore(IEmbeddingUsageStore inner, List<string> order) : IEmbeddingUsageStore
    {
        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default)
        {
            order.Add("ledger");
            return inner.RecordAsync(record, cancellationToken);
        }

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId,
            string? userId = null,
            string? agentId = null,
            DateTimeOffset? since = null,
            DateTimeOffset? until = null,
            int limit = 5000,
            CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);
    }

    private sealed class OrderRecordingBudgetService(IBudgetService inner, List<string> order) : IBudgetService
    {
        public Task<BudgetStatus> GetStatusAsync(string tenantId, string? userId = null, string? agentId = null, CancellationToken cancellationToken = default)
            => inner.GetStatusAsync(tenantId, userId, agentId, cancellationToken);

        public Task<IReadOnlyList<BudgetStatus>> GetStatusesAsync(string tenantId, CancellationToken cancellationToken = default)
            => inner.GetStatusesAsync(tenantId, cancellationToken);

        public Task ValidateAccessAsync(string tenantId, string? userId = null, string? agentId = null, CancellationToken cancellationToken = default)
            => inner.ValidateAccessAsync(tenantId, userId, agentId, cancellationToken);

        public ValueTask ValidateConversationUsageAsync(string tenantId, string? userId, string? agentId, int conversationTokens, CancellationToken cancellationToken = default)
            => inner.ValidateConversationUsageAsync(tenantId, userId, agentId, conversationTokens, cancellationToken);

        public ValueTask ValidateEmbeddingUsageAsync(string tenantId, string? userId, string? agentId, int embeddingTokens, CancellationToken cancellationToken = default)
            => inner.ValidateEmbeddingUsageAsync(tenantId, userId, agentId, embeddingTokens, cancellationToken);

        public ValueTask<BudgetReservation> ReserveTokensAsync(string tenantId, string? userId, string? agentId, long estimatedTokens, CancellationToken cancellationToken = default)
            => inner.ReserveTokensAsync(tenantId, userId, agentId, estimatedTokens, cancellationToken);

        public ValueTask<BudgetReservation> ReserveUpToAsync(string tenantId, string? userId, string? agentId, long requestedTokens, long minimumTokens, TimeSpan ttl, CancellationToken cancellationToken = default)
            => inner.ReserveUpToAsync(tenantId, userId, agentId, requestedTokens, minimumTokens, ttl, cancellationToken);

        public ValueTask<GenerationBudgetReservation> ReserveUsdUpToAsync(string tenantId, string? userId, string? agentId, decimal requested, decimal minimum, TimeSpan ttl, CancellationToken cancellationToken = default)
            => inner.ReserveUsdUpToAsync(tenantId, userId, agentId, requested, minimum, ttl, cancellationToken);

        public ValueTask ReleaseReservationAsync(BudgetReservation reservation, BudgetReleaseMode mode, CancellationToken cancellationToken = default)
        {
            order.Add("release");
            return inner.ReleaseReservationAsync(reservation, mode, cancellationToken);
        }

        public ValueTask<GenerationBudgetReservation> ReserveGenerationCostAsync(string tenantId, string? userId, string? agentId, decimal projectedCost, string currency, CancellationToken cancellationToken = default)
            => inner.ReserveGenerationCostAsync(tenantId, userId, agentId, projectedCost, currency, cancellationToken);

        public ValueTask ReleaseGenerationReservationAsync(GenerationBudgetReservation reservation, BudgetReleaseMode mode, CancellationToken cancellationToken = default)
            => inner.ReleaseGenerationReservationAsync(reservation, mode, cancellationToken);

        public ValueTask ValidateGenerationUsageAsync(string tenantId, string? userId, string? agentId, decimal projectedCost, CancellationToken cancellationToken = default)
            => inner.ValidateGenerationUsageAsync(tenantId, userId, agentId, projectedCost, cancellationToken);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamWithUsage(int input, int output, string? modelId = null)
    {
        yield return new ChatResponseUpdate { ModelId = modelId, Contents = { new TextContent("Hello!") } };
        yield return new ChatResponseUpdate
        {
            Contents =
            {
                new UsageContent(new UsageDetails
                {
                    InputTokenCount = input,
                    OutputTokenCount = output
                })
            }
        };
    }
}
