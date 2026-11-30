using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>An interrupted attempt leaves one terminal, one ledger entry and no held budget or directory.</summary>
public sealed class CliAttemptRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lari-janitor-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (IOException) { }
    }

    private sealed class MeasuredThenBlockedBackend : IAgentExecutionBackend
    {
        public string ExecutionKind => AgentExecutionKinds.Codex;
        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // The CLI reported its usage, then the worker lost the run while it was still going.
            context.Usage!.Report(new TokenUsage(30, 10));
            yield return "partial";
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    [Fact]
    public void UsageLimitIsExceededOnlyOncePastTheCap()
    {
        var usage = new AgentExecutionUsage();
        usage.SetLimit(100);
        usage.Report(new TokenUsage(60, 10));
        Assert.False(usage.LimitExceeded);
        usage.Report(new TokenUsage(30, 10));
        Assert.True(usage.LimitExceeded);
        usage.SetLimit(0);
        Assert.False(usage.LimitExceeded);
    }

    [Fact]
    public async Task ProfileTokenCapEndsTheAttemptWithABudgetEventAndKeepsTheMeasuredUsage()
    {
        var token = TestContext.Current.CancellationToken;
        var profile = new CliExecutionProfile("p", "t", AgentExecutionKinds.OpenCode, "1", true,
            [new CliProviderConnection("c", "openai", "1", true, ["m"])]) { MaxTokensPerAttempt = 100 };
        var catalog = new CliExecutionCatalog([profile]);
        var selection = catalog.Resolve("t", AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.OpenCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m"
        });
        Assert.Equal(100, selection.Profile.MaxTokensPerAttempt);

        var ledger = new InMemoryEmbeddingUsageStore();
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("a", "d") with { ExecutionKind = AgentExecutionKinds.OpenCode };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, runStore: new InMemoryRunStore(), ledgerWriter: UsageLedgerWriter.Over(ledger),
            executionBackends: [new CappedProcessBackend()]);
        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(new AgentRunRequest(agent.Id, "hi") { TenantId = "t" }, token)) events.Add(evt);

        Assert.Equal(AgentRunEventType.BudgetExceeded, events.Last().Type);
        Assert.Single(events, e => e.Type == AgentRunEventType.UsageRecorded);
        Assert.Equal(140, Assert.Single(await ledger.ListAsync("t", cancellationToken: token)).Tokens);
    }

    /// <summary>Behaves like the real backend: a reported total past the cap stops the attempt with a budget error.</summary>
    private sealed class CappedProcessBackend : IAgentExecutionBackend
    {
        public string ExecutionKind => AgentExecutionKinds.OpenCode;
        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            context.Usage!.SetLimit(100);
            context.Usage.Report(new TokenUsage(60, 10));
            yield return "step one";
            context.Usage.Report(new TokenUsage(60, 10));
            if (context.Usage.LimitExceeded)
                throw new LariException(LariErrorCategory.BudgetExceeded, "cap");
            yield return "unreachable";
            await Task.CompletedTask;
        }
    }
    [Fact]
    public async Task CancellationAfterMeasurementSettlesOnceAndEndsWithOneTerminal()
    {
        var token = TestContext.Current.CancellationToken;
        var sessions = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var budgets = new BudgetService(budgetStore, ledger);
        // Tight enough that a leaked reservation would block the second run.
        await budgetStore.UpsertAsync(new LariBudget(Guid.NewGuid(), "t", LimitType: BudgetLimitType.Tokens, Limit: 200), token);
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("a", "d") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var runs = new InMemoryRunStore();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: sessions, runStore: runs,
            budgetService: budgets, ledgerWriter: UsageLedgerWriter.Over(ledger), executionBackends: [new MeasuredThenBlockedBackend()]);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var events = new List<AgentRunEvent>();
        var runId = Guid.NewGuid();
        await foreach (var evt in runtime.RunAsync(new AgentRunRequest(agent.Id, "hi") { TenantId = "t", RunId = runId }, cancel.Token))
        {
            events.Add(evt);
            if (evt.Type == AgentRunEventType.OutputDeltaProduced) cancel.Cancel();
        }

        var terminals = events.Where(e => e.Type is AgentRunEventType.RunCompleted or AgentRunEventType.RunFailed or AgentRunEventType.RunCancelled).ToList();
        Assert.Equal(AgentRunEventType.RunCancelled, Assert.Single(terminals).Type);
        Assert.Single(events, e => e.Type == AgentRunEventType.UsageRecorded);
        Assert.Equal(40, Assert.Single(await ledger.ListAsync("t", cancellationToken: token)).Tokens);
        Assert.Equal(AgentRunState.Cancelled, (await runs.GetAsync(new AgentRunId(runId), "t", token))!.State);

        // The hold is gone and the measured 40 tokens are the only spend: a second small run still fits.
        var reservation = await budgets.ReserveTokensAsync("t", null, agent.Id.Value.ToString(), 100, token);
        await budgets.ReleaseReservationAsync(reservation, token);
    }

    private sealed class FailingFactory : ICliExecutionPlanFactory
    {
        public int Calls;
        public ValueTask<CliExecutionPlan> CreateAsync(AgentExecutionContext context, CliExecutionSelection selection, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("must not spawn");
        }
    }

    [Fact]
    public async Task ProfileDisabledAfterQueueingFailsBeforeAnythingIsSpawned()
    {
        var token = TestContext.Current.CancellationToken;
        var profile = new CliExecutionProfile("p", "t", AgentExecutionKinds.Codex, "1", false,
            [new CliProviderConnection("c", "openai", "1", true, ["m"])]);
        var factory = new FailingFactory();
        var resolver = new CatalogCliExecutionPlanResolver(new CliExecutionCatalog([profile]), factory);
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.Codex, new CliExecutionRunner(new CliProcessSupervisor()), resolver);
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.Codex, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m"
        };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, runStore: new InMemoryRunStore(), executionBackends: [backend]);

        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(new AgentRunRequest(agent.Id, "hi") { TenantId = "t" }, token)) events.Add(evt);

        Assert.Equal(AgentRunEventType.RunFailed, events.Last().Type);
        Assert.Equal(0, factory.Calls);
    }

    // The meter is process-wide and tests run in parallel, so a listener only keeps what the measuring test's own flow emits.
    private static readonly AsyncLocal<bool> Measuring = new();

    private sealed class TimedOutBackend : IAgentExecutionBackend
    {
        public string ExecutionKind => AgentExecutionKinds.Codex;
        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            context.Usage!.Report(new TokenUsage(30, 10));
            throw new CliAttemptTimedOutException(TimeSpan.FromSeconds(600));
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
    }

    [Fact]
    public async Task ATimedOutAttemptEndsTimedOutWithItsOwnMetricOutcome()
    {
        var token = TestContext.Current.CancellationToken;
        Measuring.Value = true;
        var outcomes = new List<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name == "lari.cli.attempts")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            if (!Measuring.Value) return;
            foreach (var tag in tags)
                if (tag.Key == "outcome") lock (outcomes) outcomes.Add((string)tag.Value!);
        });
        listener.Start();

        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("a", "d") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var runs = new InMemoryRunStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, runStore: runs, ledgerWriter: UsageLedgerWriter.Over(ledger),
            executionBackends: [new TimedOutBackend()]);
        var runId = Guid.NewGuid();
        var events = new List<AgentRunEvent>();
        await foreach (var evt in runtime.RunAsync(new AgentRunRequest(agent.Id, "hi") { TenantId = "t", RunId = runId }, token)) events.Add(evt);

        var terminals = events.Where(e => e.Type is AgentRunEventType.RunCompleted or AgentRunEventType.RunFailed or AgentRunEventType.RunCancelled).ToList();
        var terminal = Assert.Single(terminals);
        Assert.Equal(AgentRunEventType.RunFailed, terminal.Type);
        Assert.Contains("time limit", terminal.Message);
        Assert.Equal(AgentRunState.TimedOut, (await runs.GetAsync(new AgentRunId(runId), "t", token))!.State);
        Assert.Equal(40, Assert.Single(await ledger.ListAsync("t", cancellationToken: token)).Tokens);
        lock (outcomes) Assert.Equal(["timed_out"], outcomes);
    }

    [Fact]
    public async Task AttemptMetricsCarryOnlyKindAndOutcome()
    {
        var token = TestContext.Current.CancellationToken;
        Measuring.Value = true;
        var seen = new List<(string Name, Dictionary<string, object?> Tags)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == LariDiagnostics.ServiceName && instrument.Name.StartsWith("lari.cli.", StringComparison.Ordinal))
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            if (!Measuring.Value) return;
            var copy = new Dictionary<string, object?>();
            foreach (var tag in tags) copy[tag.Key] = tag.Value;
            lock (seen) seen.Add((instrument.Name, copy));
        });
        listener.Start();

        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("a", "d") with { ExecutionKind = AgentExecutionKinds.Codex };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, runStore: new InMemoryRunStore(),
            executionBackends: [new MeasuredThenBlockedBackend()]);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        await foreach (var evt in runtime.RunAsync(new AgentRunRequest(agent.Id, "secret prompt") { TenantId = "tenant-x" }, cancel.Token))
            if (evt.Type == AgentRunEventType.OutputDeltaProduced) cancel.Cancel();

        (string Name, Dictionary<string, object?> Tags)[] attempts;
        lock (seen) attempts = seen.Where(item => item.Name == "lari.cli.attempts").ToArray();
        var attempt = Assert.Single(attempts);
        Assert.Equal("cancelled", attempt.Tags["outcome"]);
        Assert.Equal(AgentExecutionKinds.Codex, attempt.Tags["kind"]);
        Assert.Equal(["kind", "outcome"], attempt.Tags.Keys.OrderBy(key => key, StringComparer.Ordinal));
    }

    [Fact]
    public void SweepRemovesOnlyStaleAttemptDirectories()
    {
        Directory.CreateDirectory(_root);
        var stale = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        var fresh = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        var foreign = Path.Combine(_root, "not-an-attempt");
        foreach (var directory in new[] { stale, fresh, foreign }) Directory.CreateDirectory(Path.Combine(directory, "home"));
        File.WriteAllText(Path.Combine(stale, "home", "mcp.json"), "{}");
        Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-3));
        Directory.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddHours(-3));

        var removed = CliWorkspaceJanitor.Sweep(_root, TimeSpan.FromMinutes(15), DateTimeOffset.UtcNow);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(fresh));
        Assert.True(Directory.Exists(foreign));
        Assert.Equal(0, CliWorkspaceJanitor.Sweep(Path.Combine(_root, "missing"), TimeSpan.Zero, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void SweepSessionsRemovesOnlyStaleSessionDataAndIgnoresOtherNames()
    {
        var sessions = Path.Combine(_root, "sessions");
        Directory.CreateDirectory(sessions);
        var old = DateTime.UtcNow.AddHours(-3);
        var staleDirectory = Path.Combine(sessions, Guid.NewGuid().ToString("N"));
        var staleSealed = Path.Combine(sessions, Guid.NewGuid().ToString("N") + ".sealed");
        var freshDirectory = Path.Combine(sessions, Guid.NewGuid().ToString("N"));
        var foreign = Path.Combine(sessions, "keep");
        foreach (var directory in new[] { staleDirectory, freshDirectory, foreign }) Directory.CreateDirectory(Path.Combine(directory, "home"));
        File.WriteAllText(staleSealed, "sealed");
        Directory.SetLastWriteTimeUtc(staleDirectory, old);
        Directory.SetLastWriteTimeUtc(foreign, old);
        File.SetLastWriteTimeUtc(staleSealed, old);

        var removed = CliWorkspaceJanitor.SweepSessions(_root, TimeSpan.FromHours(2), DateTimeOffset.UtcNow);

        Assert.Equal(2, removed);
        Assert.False(Directory.Exists(staleDirectory));
        Assert.False(File.Exists(staleSealed));
        Assert.True(Directory.Exists(freshDirectory));
        Assert.True(Directory.Exists(foreign));
        Assert.Equal(0, CliWorkspaceJanitor.SweepSessions(Path.Combine(_root, "missing"), TimeSpan.Zero, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void ASessionKeptAsADirectoryAndSealedIsMeasuredByItsNewestEntry()
    {
        var sessions = Path.Combine(_root, "sessions");
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(sessions, id));
        File.WriteAllText(Path.Combine(sessions, id + ".sealed"), "sealed");
        File.SetLastWriteTimeUtc(Path.Combine(sessions, id + ".sealed"), DateTime.UtcNow.AddHours(-3));

        Assert.Equal(0, CliWorkspaceJanitor.SweepSessions(_root, TimeSpan.FromHours(2), DateTimeOffset.UtcNow));
        Assert.True(Directory.Exists(Path.Combine(sessions, id)));
    }

    [Fact]
    public void EnablingCliAgentsRegistersTheJanitor()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Runtime:CliAgents:Enabled"] = "true",
            ["Runtime:CliAgents:Profiles:0:Id"] = "p",
            ["Runtime:CliAgents:Profiles:0:TenantId"] = "t",
            ["Runtime:CliAgents:Profiles:0:ExecutionKind"] = "claude-code",
            ["Runtime:CliAgents:Profiles:0:Executable"] = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Id"] = "c",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Provider"] = "anthropic",
            ["Runtime:CliAgents:Profiles:0:Connections:0:ApiKey"] = "k",
            ["Runtime:CliAgents:Profiles:0:Connections:0:Models:0"] = "m"
        }).Build();
        var services = new ServiceCollection().AddLogging().AddLariCliAgentExecution(configuration);
        using var provider = services.BuildServiceProvider();
        Assert.Contains(provider.GetServices<IHostedService>(), service => service is CliWorkspaceJanitor);
    }
}
