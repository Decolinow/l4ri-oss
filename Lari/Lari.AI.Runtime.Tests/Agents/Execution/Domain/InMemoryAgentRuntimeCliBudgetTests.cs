using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Agents.Execution;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Infrastructure.InMemory;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Conversations.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>
/// The allowance of a CLI attempt is itself a hold of the shared store: taken before the process is spawned, shared by every
/// replica, granted up to what is left, and released only after the attempt's usage is on the ledger.
/// </summary>
public sealed class InMemoryAgentRuntimeCliBudgetTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class NoProcessFactory : ICliExecutionPlanFactory
    {
        public ValueTask<CliExecutionPlan> CreateAsync(AgentExecutionContext context, CliExecutionSelection selection, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new CliExecutionPlan("none", [], ".", new Dictionary<string, string>(), "", TimeSpan.FromSeconds(5)));
    }

    /// <summary>Resolves the route, reports usage and, when given a gate, waits on it while the attempt is "running".</summary>
    private sealed class GatedBackend(CatalogCliExecutionPlanResolver resolver, int used, TaskCompletionSource? gate = null, Func<Task>? whileRunning = null)
        : IAgentExecutionBackend, IBudgetContainmentProbe
    {
        public string ExecutionKind => AgentExecutionKinds.OpenCode;
        public int? ObservedCap { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public BudgetContainment Assess(AgentExecutionContext context) => resolver.Assess(context);
        public AttemptAllowanceLimits AllowanceLimits(AgentExecutionContext context) => resolver.AllowanceLimits(context);

        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await resolver.ResolveAsync(context, cancellationToken);
            ObservedCap = context.Usage!.Limit;
            Started.TrySetResult();
            if (whileRunning is not null) await whileRunning();
            if (gate is not null) await gate.Task.WaitAsync(cancellationToken);
            context.Usage.Report(new TokenUsage(used, 0));
            yield return "done";
        }
    }

    private sealed record Rig(
        InMemoryBudgetStore Budgets, InMemoryEmbeddingUsageStore Ledger, InMemoryBudgetReservationStore Holds, InMemoryAgentRegistry Registry,
        CliExecutionProfile Profile, AgentDefinition Agent, LariBudget Budget);

    private static async Task<Rig> CreateAsync(int maxTokensPerAttempt, decimal tokenLimit = 5000)
    {
        var profile = new CliExecutionProfile("p", "t", AgentExecutionKinds.OpenCode, "1", true,
            [new CliProviderConnection("c", "openai", "1", true, ["m"])])
        { MaxTokensPerAttempt = maxTokensPerAttempt, CapFromBudget = true };
        var budgets = new InMemoryBudgetStore();
        var budget = new LariBudget(Guid.NewGuid(), "t", LimitType: BudgetLimitType.Tokens, Limit: tokenLimit, Period: BudgetPeriod.Monthly);
        await budgets.UpsertAsync(budget, Ct);
        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.OpenCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m"
        };
        registry.Register(agent);
        return new Rig(budgets, new InMemoryEmbeddingUsageStore(), new InMemoryBudgetReservationStore(), registry, profile, agent, budget);
    }

    private static (InMemoryAgentRuntime Runtime, BudgetService Service) Replica(Rig rig, GatedBackend backend)
    {
        var service = new BudgetService(rig.Budgets, rig.Ledger, usageCacheTtl: TimeSpan.Zero, reservationStore: rig.Holds);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: rig.Registry, sessionStore: new InMemoryChatStore(), runStore: new InMemoryRunStore(), budgetService: service,
            ledgerWriter: UsageLedgerWriter.Over(rig.Ledger), executionBackends: [backend]);
        return (runtime, service);
    }

    private static CatalogCliExecutionPlanResolver Resolver(Rig rig)
        => new(new CliExecutionCatalog([rig.Profile]), new NoProcessFactory(), new CliAgentOptions { TimeoutSeconds = 300 });

    private static Task<List<AgentRunEvent>> Run(InMemoryAgentRuntime runtime, Rig rig)
        => runtime.RunAsync(new AgentRunRequest(rig.Agent.Id, "hi") { TenantId = "t", UserId = "u" }, Ct).ToListAsync(cancellationToken: Ct).AsTask();

    [Fact]
    public async Task AttemptAllowanceIsHeldAndReleasedAfterTheUsageIsRecorded()
    {
        var rig = await CreateAsync(maxTokensPerAttempt: 0);
        BudgetService? service = null;
        long heldWhileRunning = -1;
        var backend = new GatedBackend(Resolver(rig), used: 1200, whileRunning: async () =>
            heldWhileRunning = await service!.GetHeldTokensAsync(rig.Budget, Ct));
        var replica = Replica(rig, backend);
        service = replica.Service;

        var events = await Run(replica.Runtime, rig);

        // The whole headroom (5,000) was held while the attempt ran: the allowance is the hold, not an estimate of the input.
        Assert.Equal(5000, heldWhileRunning);
        Assert.Equal(5000, backend.ObservedCap);
        Assert.Contains(events, item => item.Type == AgentRunEventType.RunCompleted);
        Assert.Equal(0, await service.GetHeldTokensAsync(rig.Budget, Ct));
        Assert.Equal(1200, Assert.Single(await rig.Ledger.ListAsync("t", cancellationToken: Ct)).Tokens);
    }

    [Fact]
    public async Task TwoAttemptsOnTwoServices_ShareTheHeadroom()
    {
        var rig = await CreateAsync(maxTokensPerAttempt: 4000);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new GatedBackend(Resolver(rig), used: 100, gate);
        var second = new GatedBackend(Resolver(rig), used: 100);
        var firstReplica = Replica(rig, first);
        var secondReplica = Replica(rig, second);

        var firstRun = Run(firstReplica.Runtime, rig);
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var secondEvents = await Run(secondReplica.Runtime, rig);
        gate.SetResult();
        await firstRun;

        // The first attempt holds its 4,000; the second, on another service over the same store, is granted the remaining 1,000.
        Assert.Equal(4000, first.ObservedCap);
        Assert.Equal(1000, second.ObservedCap);
        Assert.Contains(secondEvents, item => item.Type == AgentRunEventType.RunCompleted);
        Assert.Equal(0, await firstReplica.Service.GetHeldTokensAsync(rig.Budget, Ct));
    }

    [Fact]
    public async Task AnAttemptThatFindsNoRoomLeftIsRefusedBeforeTheProcessStarts()
    {
        var rig = await CreateAsync(maxTokensPerAttempt: 0);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new GatedBackend(Resolver(rig), used: 100, gate);
        var second = new GatedBackend(Resolver(rig), used: 100);
        var firstReplica = Replica(rig, first);
        var secondReplica = Replica(rig, second);

        var firstRun = Run(firstReplica.Runtime, rig);
        await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var secondEvents = await Run(secondReplica.Runtime, rig);
        gate.SetResult();
        await firstRun;

        Assert.Equal(AgentRunEventType.BudgetExceeded, secondEvents.Last().Type);
        Assert.False(second.Started.Task.IsCompleted);
    }
}
