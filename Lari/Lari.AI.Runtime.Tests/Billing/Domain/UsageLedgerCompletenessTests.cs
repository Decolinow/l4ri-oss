using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Providers.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Billing.Domain;

/// <summary>
/// A01-1: every chat call has exactly one ledger row, with its cost frozen on it (or no cost and a flag), whatever the
/// call's fate: usage reported, usage missing, a stream that broke, a cancelled run, a CLI attempt or a delegated child.
/// </summary>
[Collection(Lari.AI.Runtime.Tests.Agents.Execution.Domain.RuntimeTelemetryCollection.Name)]
public sealed class UsageLedgerCompletenessTests
{
    private const string Tenant = "tenant-1";

    [Fact]
    public async Task ACallWithUsageWritesOneRowWithTheCompleteAccounting()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var (runtime, agent) = CreateRuntime(ledger, _ => Stream(withUsage: true));

        await RunAsync(runtime, agent);

        var row = Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Token));
        Assert.Equal(EmbeddingUsagePurpose.ChatCompletion, row.Purpose);
        Assert.False(row.UsageUnavailable);
        Assert.Equal(50, row.Tokens);
        Assert.Equal(7, row.ReasoningTokens);
        Assert.Equal(3, row.CacheWrite1hTokens);
        Assert.Equal(AgentExecutionKinds.Lari, row.Executor);
        Assert.Equal("mock-provider", row.ModuleName);
        Assert.Null(row.RootRunId);
        Assert.Null(row.RepricedAt);
    }

    [Fact]
    public async Task ACallWithAPriceFreezesTheCostOnTheRow()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var pricing = new Mock<IPricingService>();
        pricing
            .Setup(p => p.GetPricingAsync("mock-provider", "model-alpha", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ModelPricing("model-alpha", 1m, 2m, Currency: "EUR"));
        var (runtime, agent) = CreateRuntime(ledger, _ => Stream(withUsage: true), pricing.Object);

        await RunAsync(runtime, agent);

        var row = Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Token));
        Assert.NotNull(row.Cost);
        Assert.Equal("EUR", row.Currency);
    }

    [Fact]
    public async Task ACallWithoutUsageWritesAnEstimatedRowThatCountsTokensAndHasNoCost()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var (runtime, agent) = CreateRuntime(ledger, _ => Stream(withUsage: false));

        await RunAsync(runtime, agent);

        var row = Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Token));
        Assert.False(row.UsageUnavailable);
        Assert.True(row.IsEstimated);
        Assert.True(row.Tokens > 0);
        Assert.Equal(row.Tokens, row.InputTokens + row.OutputTokens);
        Assert.Null(row.Cost);
        Assert.False(row.IsPartial);
        Assert.Equal(AgentExecutionKinds.Lari, row.Executor);
    }

    [Fact]
    public async Task AStreamThatBreaksAfterOutputWritesOnePartialEstimatedRow()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var (runtime, agent) = CreateRuntime(ledger, _ => FailingStream());

        await RunAsync(runtime, agent); // the run ends Failed; nothing is thrown

        var row = Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Token));
        Assert.False(row.UsageUnavailable);
        Assert.True(row.IsEstimated);
        Assert.True(row.Tokens > 0);
        Assert.True(row.IsPartial);
        Assert.Null(row.Cost);
    }

    [Fact]
    public async Task AStreamThatFailsBeforeAnyOutputWritesNoRow()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var (runtime, agent) = CreateRuntime(ledger, _ => ImmediateFailure());

        await RunAsync(runtime, agent); // the run ends Failed; nothing is thrown

        Assert.Empty(await ledger.ListAsync(Tenant, cancellationToken: Token));
    }

    [Fact]
    public async Task ACancelledCallWithNoUsageWritesAPartialEstimatedRow()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        using var cts = new CancellationTokenSource();
        var (runtime, agent) = CreateRuntime(ledger, _ => StreamThenCancel(cts));

        try
        {
            await runtime.RunAsync(
                    new AgentRunRequest(agent.Id, "Hello") { TenantId = Tenant, UserId = "user-1" }, cancellationToken: cts.Token)
                .ToListAsync(cancellationToken: Token);
        }
        catch (OperationCanceledException)
        {
            // The caller cancelled; the call it already started is still on the ledger.
        }

        var row = Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Token));
        Assert.False(row.UsageUnavailable);
        Assert.True(row.IsEstimated);
        Assert.True(row.Tokens > 0);
        Assert.True(row.IsPartial);
        Assert.Null(row.Cost);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamThenCancel(CancellationTokenSource cts)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent("Hel") } };
        await cts.CancelAsync();
    }

    [Fact]
    public async Task EmbeddingAndSupportingRowsInsideAChildToolScopeCarryTheRootRunAndTheParentSession()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(ledger));
        var root = Guid.CreateVersion7();
        var child = Guid.CreateVersion7();
        var parentSession = Guid.NewGuid().ToString();
        var context = new ToolInvocationContext("call", "search_knowledge_base", "{}", new AgentRunId(child), Tenant)
        {
            UserId = "user-1",
            WorkspaceSessionId = parentSession,
            RootRunId = new AgentRunId(root)
        };

        using (ModelCallUsageScope.BeginForTool(context, "agent-1"))
        {
            await tracker.TrackAsync(EmbeddingUsagePurpose.RagSearch, Tenant, 5, "openai", "embed", cancellationToken: Token);
        }

        var row = Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Token));
        Assert.Equal(parentSession, row.SessionId);
        Assert.Equal(root.ToString(), row.RootRunId);
        Assert.Equal(child.ToString(), row.RunId);
    }

    [Fact]
    public async Task ARunWithoutASessionWritesTheRowWithoutASessionId()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var (runtime, agent) = CreateRuntime(ledger, _ => Stream(withUsage: true));

        await RunAsync(runtime, agent);

        var row = Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Token));
        Assert.Null(row.SessionId);
    }

    [Fact]
    public async Task ADelegatedChildWritesItsRowToTheParentSessionAndIncrementsTheParentAggregate()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var sessions = new InMemoryChatStore();
        var parentSession = Guid.NewGuid();
        await sessions.UpsertAsync(new ChatSession(parentSession, Tenant, DateTimeOffset.UtcNow), cancellationToken: Token);
        var (runtime, agent) = CreateRuntime(ledger, _ => Stream(withUsage: true), sessionStore: sessions);
        var parentRun = Guid.CreateVersion7();

        // What the delegation code builds for a child: no session of its own, the parent's as the workspace session.
        await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "task")
                {
                    TenantId = Tenant,
                    UserId = "user-1",
                    WorkspaceSessionId = parentSession.ToString(),
                    ParentRunId = new AgentRunId(parentRun),
                    RootRunId = new AgentRunId(parentRun),
                    DelegationDepth = 1
                },
                cancellationToken: Token)
            .ToListAsync(cancellationToken: Token);

        var row = Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Token));
        Assert.Equal(parentSession.ToString(), row.SessionId);
        Assert.Equal(parentRun.ToString(), row.RootRunId);
        // The child's row names the child's own agent.
        Assert.Equal(agent.Name, row.AgentName);
        Assert.Equal(agent.Id.Value.ToString(), row.AgentId);

        // The aggregate is a fire-and-forget read model: wait for it to converge.
        ChatSession? stored = null;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            stored = await sessions.GetAsync(parentSession, Tenant, Token);
            if (stored is { TotalUsage.TotalTokens: > 0 }) break;
            await Task.Delay(20, Token);
        }

        Assert.Equal(50, stored!.TotalUsage.TotalTokens);
    }

    [Fact]
    public async Task ACliAttemptWithMeasuredUsageWritesTheRouteProviderAndTheExecutor()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("cli", "d") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            runStore: new InMemoryRunStore(),
            ledgerWriter: UsageLedgerWriter.Over(ledger),
            executionBackends: [new CliBackend(measured: true)]);

        await RunAsync(runtime, agent);

        var row = Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Token));
        Assert.Equal("openai", row.ModuleName);
        Assert.Equal("gpt-x", row.Model);
        Assert.Equal(AgentExecutionKinds.Codex, row.Executor);
        Assert.Equal("cli", row.AgentName);
        Assert.False(row.UsageUnavailable);
        Assert.False(row.IsEstimated);
        Assert.Equal(40, row.Tokens);
    }

    [Fact]
    public async Task ACliAttemptWhoseGatewayCouldNotReadTheUsageIsMarkedEstimated()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("cli", "d") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            runStore: new InMemoryRunStore(),
            ledgerWriter: UsageLedgerWriter.Over(ledger),
            executionBackends: [new CliBackend(measured: true, estimated: true)]);

        await RunAsync(runtime, agent);

        Assert.True(Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Token)).IsEstimated);
    }

    [Fact]
    public async Task ACliAttemptWithNoUsageWritesAnUnavailableRow()
    {
        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("cli", "d") with { ExecutionKind = AgentExecutionKinds.ClaudeCode };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: registry,
            runStore: new InMemoryRunStore(),
            ledgerWriter: UsageLedgerWriter.Over(ledger),
            executionBackends: [new CliBackend(measured: false, kind: AgentExecutionKinds.ClaudeCode)]);

        await RunAsync(runtime, agent);

        var row = Assert.Single(await ledger.ListAsync(Tenant, cancellationToken: Token));
        Assert.True(row.UsageUnavailable);
        Assert.Equal(0, row.Tokens);
        Assert.Null(row.Cost);
        Assert.Equal(AgentExecutionKinds.ClaudeCode, row.Executor);
        Assert.Equal("cli", row.AgentName);
    }

    [Fact]
    public async Task ALedgerStoreThatIsDownDoesNotFailTheRunAndTheRowAppearsAfterRecovery()
    {
        var inner = new InMemoryEmbeddingUsageStore();
        var store = new DownableStore(inner) { Down = true };
        var root = Path.Combine(Path.GetTempPath(), "lari-ledger-run-" + Guid.NewGuid().ToString("N"));
        try
        {
            var outbox = new UsageLedgerOutbox(root, 1024 * 1024, "pod");
            var options = new UsageLedgerOptions { WriteRetries = 1, RetryBaseDelayMs = 10 };
            var (runtime, agent) = CreateRuntime(inner, _ => Stream(withUsage: true), writer: new UsageLedgerWriter(store, options, outbox));

            var events = new List<AgentRunEvent>();
            await foreach (var evt in runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = Tenant, UserId = "user-1" }, cancellationToken: Token))
                events.Add(evt);

            Assert.DoesNotContain(events, e => e.Type == AgentRunEventType.RunFailed);
            Assert.Contains(events, e => e.Type == AgentRunEventType.RunCompleted);
            Assert.Empty(await inner.ListAsync(Tenant, cancellationToken: Token));
            Assert.Equal(1, outbox.PendingCount());

            store.Down = false;
            await new UsageLedgerOutboxReplayService(outbox, options, store).ReplayAsync(Token);

            var row = Assert.Single(await inner.ListAsync(Tenant, cancellationToken: Token));
            Assert.Equal(50, row.Tokens);
            Assert.Equal(0, outbox.PendingCount());
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private sealed class DownableStore(IEmbeddingUsageStore inner) : IEmbeddingUsageStore
    {
        public bool Down { get; set; }

        public ValueTask RecordAsync(EmbeddingUsageRecord record, CancellationToken cancellationToken = default)
            => Down ? throw new InvalidOperationException("the ledger store is down") : inner.RecordAsync(record, cancellationToken);

        public ValueTask<IReadOnlyList<EmbeddingUsageRecord>> ListAsync(
            string tenantId, string? userId = null, string? agentId = null, DateTimeOffset? since = null,
            DateTimeOffset? until = null, int limit = 5000, CancellationToken cancellationToken = default)
            => inner.ListAsync(tenantId, userId, agentId, since, until, limit, cancellationToken);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task RunAsync(InMemoryAgentRuntime runtime, AgentDefinition agent)
        => await runtime.RunAsync(
                new AgentRunRequest(agent.Id, "Hello") { TenantId = Tenant, UserId = "user-1" },
                cancellationToken: Token)
            .ToListAsync(cancellationToken: Token);

    private static (InMemoryAgentRuntime Runtime, AgentDefinition Agent) CreateRuntime(
        InMemoryEmbeddingUsageStore ledger,
        Func<int, IAsyncEnumerable<ChatResponseUpdate>> stream,
        IPricingService? pricing = null,
        InMemoryChatStore? sessionStore = null,
        IUsageLedgerWriter? writer = null)
    {
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("TestAgent", "Desc", "System Prompt");
        registry.Register(agent);
        var client = new Mock<IChatClient>();
        client
            .Setup(c => c.GetStreamingResponseAsync(
                It.IsAny<IEnumerable<ChatMessage>>(), It.IsAny<ChatOptions>(), It.IsAny<CancellationToken>()))
            .Returns((IEnumerable<ChatMessage> _, ChatOptions _, CancellationToken _) => stream(0));
        client
            .Setup(c => c.GetService(It.Is<Type>(t => t == typeof(ChatClientMetadata)), It.IsAny<object?>()))
            .Returns(new ChatClientMetadata("mock-provider", new Uri("https://example.invalid"), "model-alpha"));

        return (new InMemoryAgentRuntime(
            agentRegistry: registry,
            chatClientProvider: new DefaultChatClientProvider(client.Object),
            sessionStore: sessionStore,
            ledgerWriter: writer ?? UsageLedgerWriter.Over(ledger),
            pricingService: pricing), agent);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Stream(bool withUsage)
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent("Hello!") } };
        if (!withUsage) yield break;
        yield return new ChatResponseUpdate
        {
            Contents =
            {
                new UsageContent(new UsageDetails
                {
                    InputTokenCount = 30,
                    OutputTokenCount = 20,
                    ReasoningTokenCount = 7,
                    AdditionalCounts = new AdditionalPropertiesDictionary<long>
                    {
                        ["cache_write_input_tokens"] = 5,
                        ["cache_write_1h_input_tokens"] = 3
                    }
                })
            }
        };
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> FailingStream()
    {
        yield return new ChatResponseUpdate { Contents = { new TextContent("Hel") } };
        await Task.Yield();
        throw new InvalidOperationException("the connection broke");
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ImmediateFailure()
    {
        await Task.Yield();
        throw new InvalidOperationException("refused");
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private sealed class CliBackend(bool measured, bool estimated = false, string kind = AgentExecutionKinds.Codex) : IAgentExecutionBackend
    {
        public string ExecutionKind => kind;

        public async IAsyncEnumerable<string> ExecuteAsync(
            AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (measured)
            {
                context.Usage!.SetRoute("openai", "gpt-x");
                context.Usage.Report(new TokenUsage(30, 10));
                if (estimated) context.Usage.MarkEstimated();
            }

            yield return "done";
            await Task.CompletedTask;
        }
    }
}
