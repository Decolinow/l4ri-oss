using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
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
/// the run pre-flight emits a single BudgetAlert when
/// an active budget crosses its alert threshold, blocks when a budget is
/// exceeded, and stops the run mid-loop when a per-conversation token limit is
/// breached. The runtime passes the running agent id so agent-scoped budgets
/// apply.
/// </summary>
public sealed class AgentRuntimeBudgetTests
{
    private sealed class ClosedBrand(string brandId) : IRunSpendGate
    {
        public ValueTask<string?> RefusalAsync(string tenantId, string brand, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(brand == brandId ? "brand ceiling reached" : null);
    }

    [Theory]
    [InlineData("closed", false)]
    [InlineData("open", true)]
    [InlineData(null, true)]
    public async Task RunAsync_DoesNotStartTheModelForABrandOverItsCeiling(string? brandId, bool runs)
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(),
            sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(),
            executionBackends: [new FakeBackend()],
            runSpendGate: new ClosedBrand("closed"));

        var events = new List<AgentRunEvent>();
        var failure = await Record.ExceptionAsync(async () =>
        {
            await foreach (var item in runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", BrandId = brandId }, token))
            {
                events.Add(item);
            }
        });

        Assert.Equal(runs, events.Any(item => item.Type == AgentRunEventType.RunCompleted));
        Assert.Equal(!runs, events.Any(item => item.Type == AgentRunEventType.BudgetExceeded));
        if (runs)
        {
            Assert.Null(failure);
        }
    }

    [Fact]
    public async Task RunAsync_DispatchesRegisteredBackendThroughRunEvents()
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(),
            sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(),
            executionBackends: [new FakeBackend()]);

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1" }, token)
            .ToListAsync(cancellationToken: token);

        Assert.Contains(events, item => item.Type == AgentRunEventType.RunStarted);
        Assert.Contains(events, item => item.Type == AgentRunEventType.OutputDeltaProduced && item.Message == "response");
        Assert.Contains(events, item => item.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task RunAsync_MarksBackendFailureAndDoesNotCompleteSuccessfully()
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var runId = Guid.CreateVersion7();
        var runStore = new InMemoryRunStore();
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(),
            sessionStore: new InMemoryChatStore(),
            runStore: runStore,
            executionBackends: [new FakeBackend(fail: true)]);

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", RunId = runId }, token)
            .ToListAsync(cancellationToken: token);

        Assert.Contains(events, item => item.Type == AgentRunEventType.RunFailed);
        Assert.DoesNotContain(events, item => item.Type == AgentRunEventType.RunCompleted);
        var run = await runStore.GetAsync(new AgentRunId(runId), "tenant-1", token);
        Assert.Equal(AgentRunState.Failed, run!.State);
    }

    [Fact]
    public async Task RunAsync_PassesAuthorizedHistoryToBackendWithoutCurrentInput()
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var chat = new InMemoryChatStore();
        var sessionId = Guid.CreateVersion7();
        await chat.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow, "user-1"), token);
        await chat.AddAsync(new ChatMessageRecord(Guid.CreateVersion7(), sessionId, ChatRole.User, DateTimeOffset.UtcNow)
        {
            Content = "old message",
            TenantId = "tenant-1"
        }, token);
        var backend = new FakeBackend();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: chat, messageStore: chat,
            runStore: new InMemoryRunStore(), executionBackends: [backend]);

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "new message")
        {
            TenantId = "tenant-1", UserId = "user-1", SessionId = sessionId.ToString()
        }, token).ToListAsync(cancellationToken: token);

        Assert.Equal("old message", Assert.Single(backend.History!).Content);
        var stored = await chat.GetHistoryAsync(sessionId, "tenant-1", cancellationToken: token);
        Assert.Equal(3, stored.Count);
    }

    [Fact]
    public async Task RunAsync_RejectsOtherUsersSessionBeforeBackendRuns()
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var chat = new InMemoryChatStore();
        var sessionId = Guid.CreateVersion7();
        await chat.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow, "user-1"), token);
        var backend = new FakeBackend();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: chat, messageStore: chat,
            runStore: new InMemoryRunStore(), executionBackends: [backend]);

        var error = await Assert.ThrowsAsync<LariException>(async () =>
            await runtime.RunAsync(new AgentRunRequest(agent.Id, "Hello")
            {
                TenantId = "tenant-1", UserId = "user-2", SessionId = sessionId.ToString()
            }, token).ToListAsync(cancellationToken: token));
        Assert.Equal(LariErrorCategory.Unauthorized, error.Category);
        Assert.Null(backend.History);
    }

    [Theory]
    [InlineData(null, "Scope: Tenant")]
    [InlineData("user-1", "Scope: User")]
    public async Task RunAsync_NamesTheScopeOfTheBudgetThatRefusedTheRun_NotTheCaller(string? budgetUser, string expected)
    {
        var token = TestContext.Current.CancellationToken;
        var budgetStore = new InMemoryBudgetStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        // A limit already used up at the start: the pre-start check refuses the run and names the scope of the budget, not of the caller.
        await budgetStore.UpsertAsync(new LariBudget(Guid.CreateVersion7(), "tenant-1", UserId: budgetUser,
            LimitType: BudgetLimitType.Tokens, Limit: 0, Period: BudgetPeriod.Monthly), token);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: new InMemoryChatStore(), runStore: new InMemoryRunStore(),
            budgetService: new BudgetService(budgetStore, new InMemoryEmbeddingUsageStore()), executionBackends: [new FakeBackend()]);

        var events = new List<AgentRunEvent>();
        var failure = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var evt in runtime.RunAsync(new AgentRunRequest(agent.Id, "hello") { TenantId = "tenant-1", UserId = "user-1" }, token))
            {
                events.Add(evt);
            }
        });

        var refused = Assert.Single(events, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.Contains(expected, refused.Message);
        Assert.Contains(expected, failure.Message);
    }

    [Fact]
    public async Task RunAsync_RefusesCliAttemptBeforeSpawn_WhenInputExceedsTokenBudget()
    {
        var token = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        var budgetService = new BudgetService(budgetStore, new InMemoryEmbeddingUsageStore());
        await budgetStore.UpsertAsync(new LariBudget(Guid.CreateVersion7(), "tenant-1",
            LimitType: BudgetLimitType.Tokens, Limit: 10, Period: BudgetPeriod.Monthly), token);
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var backend = new FakeBackend();
        var runStore = new InMemoryRunStore();
        var runId = Guid.CreateVersion7();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: sessionStore, runStore: runStore,
            budgetService: budgetService, executionBackends: [backend]);

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, new string('x', 2_000))
        {
            TenantId = "tenant-1", UserId = "user-1", RunId = runId
        }, token).ToListAsync(cancellationToken: token);

        Assert.Contains(events, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.False(backend.Started);
        Assert.Equal(AgentRunState.Failed, (await runStore.GetAsync(new AgentRunId(runId), "tenant-1", token))!.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_SettlesCliUsageIntoLedger_EvenWhenTheAttemptFails(bool fail)
    {
        var token = TestContext.Current.CancellationToken;
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var backend = new FakeBackend(fail, new TokenUsage(100, 20, 30, 5));
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(), ledgerWriter: UsageLedgerWriter.Over(ledger), executionBackends: [backend]);

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "Hello")
        {
            TenantId = "tenant-1", UserId = "user-1"
        }, token).ToListAsync(cancellationToken: token);

        var recorded = Assert.Single(events, e => e.Type == AgentRunEventType.UsageRecorded);
        Assert.Equal(100, ((LariUsageRecorded)recorded.Data!).Tokens.InputTokens);
        var record = Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: token));
        Assert.Equal(100, record.InputTokens);
        Assert.Equal(20, record.OutputTokens);
        Assert.Equal(30, record.CacheReadTokens);
        Assert.Equal(5, record.CacheWriteTokens);
        Assert.Equal(AgentExecutionKinds.Codex, record.ModuleName);
        Assert.Equal(fail, events.Any(e => e.Type == AgentRunEventType.RunFailed));
    }

    [Fact]
    public async Task RunAsync_PricesCliUsageWithTheConnectionsProviderAndModel()
    {
        var token = TestContext.Current.CancellationToken;
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var pricing = new Mock<IPricingService>();
        pricing.Setup(p => p.GetPricingAsync("anthropic", "claude-x", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModelPricing("claude-x", 3m, 15m, 0.3m, 3.75m, "EUR"));
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(), ledgerWriter: UsageLedgerWriter.Over(ledger), pricingService: pricing.Object,
            executionBackends: [new FakeBackend(usage: new TokenUsage(1_000_000, 100_000, 200_000, 40_000), routed: true)]);

        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1" }, token)
            .ToListAsync(cancellationToken: token);

        // 3.00 input + 1.50 output + 0.06 cache read + 0.15 cache write
        var recorded = (LariUsageRecorded)Assert.Single(events, e => e.Type == AgentRunEventType.UsageRecorded).Data!;
        Assert.Equal(4.71m, recorded.EstimatedCost);
        Assert.Equal("EUR", recorded.Currency);
        var record = Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: token));
        Assert.Equal(4.71m, record.Cost);
        Assert.Equal("EUR", record.Currency);
        Assert.Equal("claude-x", record.Model);
    }

    [Fact]
    public async Task RunAsync_LeavesCliCostUnknownWhenThereIsNoPrice()
    {
        var token = TestContext.Current.CancellationToken;
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var pricing = new Mock<IPricingService>();
        pricing.Setup(p => p.GetPricingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((ModelPricing?)null);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore(), ledgerWriter: UsageLedgerWriter.Over(ledger), pricingService: pricing.Object,
            executionBackends: [new FakeBackend(usage: new TokenUsage(10, 5), routed: true)]);

        await runtime.RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1" }, token).ToListAsync(cancellationToken: token);

        Assert.Null(Assert.Single(await ledger.ListAsync("tenant-1", cancellationToken: token)).Cost);
    }

    private sealed class ProbedBackend(BudgetContainment containment) : IAgentExecutionBackend, IBudgetContainmentProbe
    {
        public string ExecutionKind => AgentExecutionKinds.Codex;
        public bool Started { get; private set; }
        public BudgetContainment Assess(AgentExecutionContext context) => containment;

        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            Started = true;
            yield return "ok";
        }
    }

    private static async Task<(List<AgentRunEvent> Events, ProbedBackend Backend)> RunWithContainmentAsync(
        BudgetContainment containment, LariBudget? budget)
    {
        var token = TestContext.Current.CancellationToken;
        var sessions = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        if (budget is not null) await budgetStore.UpsertAsync(budget, token);
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var backend = new ProbedBackend(containment);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: sessions, runStore: new InMemoryRunStore(),
            budgetService: new BudgetService(budgetStore, new InMemoryEmbeddingUsageStore()), executionBackends: [backend]);
        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "hello") { TenantId = "tenant-1", UserId = "user-1" }, token)
            .ToListAsync(cancellationToken: token);
        return (events, backend);
    }

    private static LariBudget TokenBudget(bool unlimited = false) =>
        new(Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Tokens, Limit: 1_000_000, Period: BudgetPeriod.Monthly, IsUnlimited: unlimited);

    [Theory]
    [InlineData(0.003, 100_000, false)] // the 100000 token cap is sent as it is: 0.2 USD of output alone does not fit
    [InlineData(0.01, 100_000, false)]
    [InlineData(0.003, 1_000, true)] // 1000 tokens of output cost 0.002 USD and fit
    [InlineData(1, 100_000, true)]
    [InlineData(0.01, 100, true)]
    public async Task RunAsync_RefusesAModelCallWhoseEstimatedCostDoesNotFitTheCurrencyBudget(double limit, int maxOutputTokens, bool sent)
    {
        var token = TestContext.Current.CancellationToken;
        var budgetStore = new InMemoryBudgetStore();
        await budgetStore.UpsertAsync(new LariBudget(
            Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Currency, Limit: (decimal)limit, Currency: "USD"), token);
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { MaxOutputTokens = maxOutputTokens };
        registry.Register(agent);
        var pricing = new Mock<IPricingService>();
        pricing.Setup(p => p.GetPricingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModelPricing("model-alpha", PricePer1MInput: 1m, PricePer1MOutput: 2m));
        var client = new Mock<IChatClient>();
        client.Setup(c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => StreamWithUsage(40, 30));
        client.Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, chatClientProvider: new DefaultChatClientProvider(client.Object),
            runStore: new InMemoryRunStore(), pricingService: pricing.Object,
            budgetService: new BudgetService(budgetStore, new InMemoryEmbeddingUsageStore()));

        // Twice: a refused call leaves no hold behind, and an admitted one releases what it held.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1" }, token)
                .ToListAsync(cancellationToken: token);

            if (sent)
            {
                Assert.DoesNotContain(events, item => item.Type == AgentRunEventType.BudgetExceeded);
            }
            else
            {
                var refused = Assert.Single(events, item => item.Type == AgentRunEventType.BudgetExceeded);
                Assert.Contains("estimated cost", refused.Message, StringComparison.Ordinal);
            }
        }

        client.Verify(
            c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()),
            sent ? Times.Exactly(2) : Times.Never());
    }

    [Fact]
    public async Task RunAsync_RefusesAnUncontainedRoute_WhenALimitedBudgetApplies()
    {
        var (events, backend) = await RunWithContainmentAsync(new BudgetContainment(true, false), TokenBudget());
        var denied = Assert.Single(events, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.Contains("hard cap", denied.Message);
        Assert.False(backend.Started);
    }

    [Theory]
    [InlineData(true, true, false)]   // route attests containment
    [InlineData(false, false, false)] // policy off: estimate mode
    [InlineData(true, false, true)]   // no budget at all
    public async Task RunAsync_AdmitsTheRoute_WhenContainedPolicyIsOffOrNoLimitApplies(bool required, bool provided, bool noBudget)
    {
        var (events, backend) = await RunWithContainmentAsync(new BudgetContainment(required, provided), noBudget ? null : TokenBudget());
        Assert.True(backend.Started);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task RunAsync_AdmitsAnUncontainedRoute_WhenOnlyAnUnlimitedBudgetExists()
    {
        var (events, backend) = await RunWithContainmentAsync(new BudgetContainment(true, false), TokenBudget(unlimited: true));
        Assert.True(backend.Started);
        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    private static async Task<(InMemoryAgentRuntime Runtime, AgentDefinition Agent, InMemoryChatStore Sessions, Guid SessionId, FakeBackend Backend, InMemoryRunStore Runs)>
        ConversationHarnessAsync(TokenUsage? sessionTotal, TokenUsage? backendUsage)
    {
        var token = TestContext.Current.CancellationToken;
        var sessions = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        var budgets = new BudgetService(budgetStore, new InMemoryEmbeddingUsageStore());
        await budgetStore.UpsertAsync(new LariBudget(Guid.CreateVersion7(), "tenant-1", LimitType: BudgetLimitType.Tokens,
            Limit: 100_000, MaxTokensPerConversation: 50, Period: BudgetPeriod.Monthly), token);
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var sessionId = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow, "user-1")
        {
            TotalUsage = sessionTotal ?? new TokenUsage(0, 0, 0, 0)
        }, cancellationToken: token);
        var backend = new FakeBackend(usage: backendUsage);
        var runs = new InMemoryRunStore();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: sessions, messageStore: sessions,
            runStore: runs, budgetService: budgets, executionBackends: [backend]);
        return (runtime, agent, sessions, sessionId, backend, runs);
    }

    private static Task<List<AgentRunEvent>> RunInSession(InMemoryAgentRuntime runtime, AgentDefinition agent, Guid sessionId, Guid runId) =>
        runtime.RunAsync(new AgentRunRequest(agent.Id, "hello")
        {
            TenantId = "tenant-1", UserId = "user-1", SessionId = sessionId.ToString(), RunId = runId
        }, TestContext.Current.CancellationToken).ToListAsync(cancellationToken: TestContext.Current.CancellationToken).AsTask();

    [Fact]
    public async Task RunAsync_RefusesCliAttempt_WhenTheConversationIsAlreadyOverItsLimit()
    {
        var h = await ConversationHarnessAsync(new TokenUsage(40, 30, 0, 0), new TokenUsage(1, 1));
        var runId = Guid.CreateVersion7();

        var events = await RunInSession(h.Runtime, h.Agent, h.SessionId, runId);

        Assert.Contains(events, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.False(h.Backend.Started);
        Assert.Equal(AgentRunState.Failed, (await h.Runs.GetAsync(new AgentRunId(runId), "tenant-1", TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task RunAsync_FailsCliRun_WhenMeasuredUsagePushesTheConversationOverItsLimit()
    {
        var h = await ConversationHarnessAsync(null, new TokenUsage(40, 30));
        var runId = Guid.CreateVersion7();

        var events = await RunInSession(h.Runtime, h.Agent, h.SessionId, runId);

        Assert.True(h.Backend.Started);
        Assert.Contains(events, e => e.Type == AgentRunEventType.UsageRecorded);
        Assert.Contains(events, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.Equal(AgentRunState.Failed, (await h.Runs.GetAsync(new AgentRunId(runId), "tenant-1", TestContext.Current.CancellationToken))!.State);
        var session = await h.Sessions.GetAsync(h.SessionId, "tenant-1", TestContext.Current.CancellationToken);
        Assert.Equal(70, session!.TotalUsage.TotalTokens);

        // A retry is refused at admission: the breaching attempt is not paid for a second time.
        var retry = await RunInSession(h.Runtime, h.Agent, h.SessionId, Guid.CreateVersion7());
        Assert.Contains(retry, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.DoesNotContain(retry, e => e.Type == AgentRunEventType.UsageRecorded);
    }

    [Fact]
    public async Task RunAsync_AccumulatesCliUsageIntoTheConversation_WhenWithinTheLimit()
    {
        var h = await ConversationHarnessAsync(null, new TokenUsage(10, 5));

        var events = await RunInSession(h.Runtime, h.Agent, h.SessionId, Guid.CreateVersion7());

        Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
        // The session cache converges in the background, so wait for it briefly.
        var total = 0;
        for (var i = 0; i < 50 && total == 0; i++)
        {
            total = (await h.Sessions.GetAsync(h.SessionId, "tenant-1", TestContext.Current.CancellationToken))!.TotalUsage.TotalTokens;
            if (total == 0) await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        Assert.Equal(15, total);
    }

    private sealed class FakeBackend(bool fail = false, TokenUsage? usage = null, bool routed = false) : IAgentExecutionBackend
    {
        public string ExecutionKind => AgentExecutionKinds.Codex;
        public IReadOnlyList<ChatMessageRecord>? History { get; private set; }
        public bool Started { get; private set; }

        public async IAsyncEnumerable<string> ExecuteAsync(
            AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            History = context.History;
            Started = true;
            if (routed) context.Usage!.SetRoute("anthropic", "claude-x");
            if (usage is not null) context.Usage!.Report(usage);
            if (fail) throw new InvalidOperationException("internal backend detail");
            yield return "response";
        }
    }

    [Theory]
    [InlineData(AgentExecutionKinds.ClaudeCode)]
    [InlineData(AgentExecutionKinds.Codex)]
    [InlineData(AgentExecutionKinds.OpenCode)]
    [InlineData("unknown")]
    public async Task RunAsync_RejectsUnavailableExecutionBackend(string executionKind)
    {
        var token = TestContext.Current.CancellationToken;
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc") with { ExecutionKind = executionKind };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(MockChatClient().Object),
            sessionStore: new InMemoryChatStore(),
            runStore: new InMemoryRunStore());

        var error = await Assert.ThrowsAsync<LariException>(async () =>
            await runtime.RunAsync(new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1" }, token)
                .ToListAsync(cancellationToken: token));

        Assert.Equal(LariErrorCategory.InvalidRequest, error.Category);
    }

    [Fact]
    public async Task RunAsync_EmitsBudgetAlert_WhenThresholdCrossedButNotExceeded()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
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
                Limit: 100,
                AlertThreshold: 0.8m,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await embeddingStore.RecordAsync(
            new EmbeddingUsageRecord(Guid.CreateVersion7(), "tenant-1", EmbeddingUsagePurpose.ChatCompletion, 0, UserId: "user-1", Cost: 85m, Currency: "USD", Timestamp: DateTimeOffset.UtcNow),
            cancellationToken);

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(MockChatClient().Object),
            sessionStore: sessionStore,
            runStore: runStore,
            budgetService: budgetService);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello")
                {
                    TenantId = "tenant-1",
                    UserId = "user-1",
                    RunId = Guid.CreateVersion7()
                },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        Assert.Contains(events, @event => @event.Type == AgentRunEventType.BudgetAlert);
        Assert.Contains(events, @event => @event.Type == AgentRunEventType.RunCompleted);
        Assert.DoesNotContain(events, @event => @event.Type == AgentRunEventType.BudgetExceeded);
    }

    [Fact]
    public async Task RunAsync_RefusesTheCallBeforeItIsMade_WhenItsInputAloneExceedsTheTokenBudget()
    {
        // The input the call sends is held against the token budget before the call, so a call that
        // cannot fit is refused and the model is never reached.
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        var budgetService = new BudgetService(budgetStore, new InMemoryEmbeddingUsageStore());
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);
        await budgetStore.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                LimitType: BudgetLimitType.Tokens,
                Limit: 10,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        var chat = MockChatClient();

        var events = await new InMemoryAgentRuntime(
                agentRegistry: registry,
                chatClientProvider: new DefaultChatClientProvider(chat.Object),
                sessionStore: sessionStore,
                runStore: new InMemoryRunStore(),
                budgetService: budgetService)
            .RunAsync(
                new AgentRunRequest(agent.Id, new string('x', 2_000))
                {
                    TenantId = "tenant-1",
                    UserId = "user-1",
                    RunId = Guid.CreateVersion7()
                },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        Assert.Contains(events, @event => @event.Type == AgentRunEventType.BudgetExceeded);
        chat.Verify(
            client => client.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RunAsync_ThrowsAndEmitsBudgetExceeded_WhenBudgetExceededPreRun()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        var embeddingStore = new InMemoryEmbeddingUsageStore();
        var budgetService = new BudgetService(budgetStore, embeddingStore);
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);

        await budgetStore.UpsertAsync(
            new LariBudget(
                Guid.CreateVersion7(),
                "tenant-1",
                Limit: 100,
                Period: BudgetPeriod.Monthly),
            cancellationToken);
        await embeddingStore.RecordAsync(
            new EmbeddingUsageRecord(Guid.CreateVersion7(), "tenant-1", EmbeddingUsagePurpose.ChatCompletion, 0, UserId: "user-1", Cost: 150m, Currency: "USD", Timestamp: DateTimeOffset.UtcNow),
            cancellationToken);

        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(MockChatClient().Object),
            sessionStore: sessionStore,
            budgetService: budgetService);

        var events = new List<AgentRunEvent>();
        var exception = await Assert.ThrowsAsync<LariException>(async () =>
        {
            await foreach (var @event in runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello")
                {
                    TenantId = "tenant-1",
                    UserId = "user-1",
                    RunId = Guid.CreateVersion7()
                },
                cancellationToken: cancellationToken))
            {
                events.Add(@event);
            }
        });

        Assert.Equal(LariErrorCategory.BudgetExceeded, exception.Category);
        Assert.Contains(events, @event => @event.Type == AgentRunEventType.BudgetExceeded);
    }

    [Fact]
    public async Task RunAsync_StopsRunMidLoop_WhenPerConversationLimitBreached()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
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
                Limit: 100_000, // above the call's hold: the output reserve of the host counts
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
            budgetService: budgetService);

        var runId = Guid.CreateVersion7();
        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello")
                {
                    TenantId = "tenant-1",
                    SessionId = sessionId.ToString(),
                    RunId = runId
                },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        var exceeded = Assert.Single(
            events,
            @event => @event.Type == AgentRunEventType.BudgetExceeded);
        Assert.Contains("Per-conversation", exceeded.Message);
        Assert.DoesNotContain(events, @event => @event.Type == AgentRunEventType.RunCompleted);

        var run = await runStore.GetAsync(new AgentRunId(runId), "tenant-1", cancellationToken);
        Assert.Equal(AgentRunState.Failed, run!.State);

        // The breaching call was made, so it counts against the conversation.
        var session = await sessionStore.GetAsync(sessionId, "tenant-1", cancellationToken);
        Assert.Equal(70, session!.TotalUsage.TotalTokens);

        // A retry is refused before the model is called again.
        var retry = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = "tenant-1", SessionId = sessionId.ToString() },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);
        Assert.Contains(retry, @event => @event.Type == AgentRunEventType.BudgetExceeded);
        mockClient.Verify(
            c => c.GetStreamingResponseAsync(It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()),
            Times.Once);
        session = await sessionStore.GetAsync(sessionId, "tenant-1", cancellationToken);
        Assert.Equal(70, session!.TotalUsage.TotalTokens);
    }

    [Fact]
    public async Task RunAsync_PerConversationLimitIncludesEmbeddingTokens()
    {
        // per-conversation token budgets must count embedding tokens too;
        // a session with prior embedding usage must breach even when the chat
        // usage alone fits.
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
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
                Limit: 100_000, // above the call's hold: the output reserve of the host counts
                MaxTokensPerConversation: 50,
                Period: BudgetPeriod.Monthly),
            cancellationToken);

        var sessionId = Guid.NewGuid();
        await sessionStore.UpsertAsync(
            new ChatSession(sessionId, "tenant-1", DateTimeOffset.UtcNow)
            {
                EmbeddingTokens = 40
            },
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
            runStore: runStore,
            budgetService: budgetService);

        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello")
                {
                    TenantId = "tenant-1",
                    SessionId = sessionId.ToString(),
                    RunId = Guid.CreateVersion7()
                },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        var exceeded = Assert.Single(
            events,
            @event => @event.Type == AgentRunEventType.BudgetExceeded);
        Assert.Contains("Per-conversation", exceeded.Message);
        Assert.DoesNotContain(events, @event => @event.Type == AgentRunEventType.RunCompleted);
    }

    private static Mock<IChatClient> MockChatClient()
    {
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
        return mockClient;
    }

    [Fact]
    public async Task RunAsync_WhenTheConversationIsAlreadyOverItsLimit_MakesNoProviderCall()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionStore = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        var budgetService = new BudgetService(budgetStore, new InMemoryEmbeddingUsageStore());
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
        // Already above the limit of 50: the limit is only breached by a total greater than it.
        await sessionStore.IncrementUsageAsync(
            sessionId, "tenant-1", "mock-provider", "model-alpha", new TokenUsage(60, 0), 0m, null, cancellationToken);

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
            budgetService: budgetService);

        var runId = Guid.CreateVersion7();
        var events = await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello")
                {
                    TenantId = "tenant-1",
                    SessionId = sessionId.ToString(),
                    RunId = runId
                },
                cancellationToken: cancellationToken)
            .ToListAsync(cancellationToken: cancellationToken);

        Assert.Single(events, @event => @event.Type == AgentRunEventType.BudgetExceeded);
        var run = await runStore.GetAsync(new AgentRunId(runId), "tenant-1", cancellationToken);
        Assert.Equal(AgentRunState.Failed, run!.State);
        mockClient.Verify(
            c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(),
                It.IsAny<ChatOptions>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamWithUsage(int input, int output)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent("Hello!") } };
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
