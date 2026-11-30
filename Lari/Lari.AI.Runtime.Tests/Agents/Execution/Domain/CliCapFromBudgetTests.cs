using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Shared.Errors;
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

/// <summary>A profile that opts in gets its per-attempt cap from the remaining budget.</summary>
public sealed class CliCapFromBudgetTests
{
    private sealed class NoProcessFactory : ICliExecutionPlanFactory
    {
        public ValueTask<CliExecutionPlan> CreateAsync(AgentExecutionContext context, CliExecutionSelection selection, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new CliExecutionPlan("none", [], ".", new Dictionary<string, string>(), "", TimeSpan.FromSeconds(5)));
    }

    /// <summary>Resolves the route like the CLI backend does, then reports usage step by step and stops at the cap.</summary>
    private sealed class SteppedCliBackend(CatalogCliExecutionPlanResolver resolver, params int[] steps) : IAgentExecutionBackend, IBudgetContainmentProbe
    {
        public string ExecutionKind => AgentExecutionKinds.OpenCode;
        public int? ObservedCap { get; private set; }
        public bool Started { get; private set; }
        public BudgetContainment Assess(AgentExecutionContext context) => resolver.Assess(context);

        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await resolver.ResolveAsync(context, cancellationToken);
            Started = true;
            ObservedCap = context.Usage!.Limit;
            foreach (var step in steps)
            {
                context.Usage.Report(new TokenUsage(step, 0));
                if (context.Usage.LimitExceeded)
                    throw new LariException(LariErrorCategory.BudgetExceeded, "cap");
                yield return "step";
            }
        }
    }

    private sealed record Outcome(List<AgentRunEvent> Events, SteppedCliBackend Backend, InMemoryEmbeddingUsageStore Ledger);

    private static async Task<Outcome> RunAsync(bool capFromBudget, int maxTokens, int? budgetLimit, int[] steps,
        Func<BudgetService, Task>? beforeRun = null, bool unlimitedBudget = false)
    {
        var token = TestContext.Current.CancellationToken;
        var profile = new CliExecutionProfile("p", "t", AgentExecutionKinds.OpenCode, "1", true,
            [new CliProviderConnection("c", "openai", "1", true, ["m"])])
        { MaxTokensPerAttempt = maxTokens, CapFromBudget = capFromBudget };
        var resolver = new CatalogCliExecutionPlanResolver(new CliExecutionCatalog([profile]), new NoProcessFactory());
        var backend = new SteppedCliBackend(resolver, steps);

        var sessions = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        var ledger = new InMemoryEmbeddingUsageStore();
        var budgets = new BudgetService(budgetStore, ledger);
        if (budgetLimit is { } limit)
            await budgetStore.UpsertAsync(new LariBudget(Guid.NewGuid(), "t", LimitType: BudgetLimitType.Tokens, Limit: limit,
                IsUnlimited: unlimitedBudget), token);
        if (beforeRun is not null) await beforeRun(budgets);

        var registry = new InMemoryAgentRegistry();
        var agent = AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.OpenCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m"
        };
        registry.Register(agent);
        var runtime = new InMemoryAgentRuntime(agentRegistry: registry, sessionStore: sessions, runStore: new InMemoryRunStore(),
            budgetService: budgets, ledgerWriter: UsageLedgerWriter.Over(ledger), executionBackends: [backend]);
        var events = await runtime.RunAsync(new AgentRunRequest(agent.Id, "hi") { TenantId = "t" }, token)
            .ToListAsync(cancellationToken: token);
        return new Outcome(events, backend, ledger);
    }

    [Fact]
    public async Task TheAttemptIsStoppedOncePastTheRemainingBudgetAndKeepsTheMeasuredUsage()
    {
        var outcome = await RunAsync(capFromBudget: true, maxTokens: 0, budgetLimit: 5000, steps: [3000, 3000]);

        Assert.Equal(5000, outcome.Backend.ObservedCap);
        Assert.Equal(AgentRunEventType.BudgetExceeded, outcome.Events.Last().Type);
        Assert.Equal(6000, Assert.Single(await outcome.Ledger.ListAsync("t", cancellationToken: TestContext.Current.CancellationToken)).Tokens);
    }

    [Fact]
    public async Task WithoutTheOptionTheSameAttemptCompletes()
    {
        var outcome = await RunAsync(capFromBudget: false, maxTokens: 0, budgetLimit: 5000, steps: [3000, 3000]);

        Assert.Null(outcome.Backend.ObservedCap);
        Assert.Contains(outcome.Events, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.Equal(6000, Assert.Single(await outcome.Ledger.ListAsync("t", cancellationToken: TestContext.Current.CancellationToken)).Tokens);
    }

    [Theory]
    [InlineData(2000, 2000)]
    [InlineData(0, 5000)]
    [InlineData(9000, 5000)]
    public async Task TheEffectiveCapIsTheLowerOfTheProfileCapAndTheHeadroom(int maxTokens, int expected)
    {
        var outcome = await RunAsync(capFromBudget: true, maxTokens, budgetLimit: 5000, steps: [1]);

        Assert.Equal(expected, outcome.Backend.ObservedCap);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoApplicableLimitedBudgetDerivesNoCapAndRefusesNothing(bool unlimitedBudget)
    {
        var outcome = await RunAsync(capFromBudget: true, maxTokens: 0, budgetLimit: unlimitedBudget ? 100 : null,
            steps: [3000], unlimitedBudget: unlimitedBudget);

        Assert.Null(outcome.Backend.ObservedCap);
        Assert.Contains(outcome.Events, e => e.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task TokensHeldByRunningAttemptsAreSubtractedAndAnExhaustedBudgetRefusesBeforeSpawn()
    {
        var outcome = await RunAsync(capFromBudget: true, maxTokens: 0, budgetLimit: 5000, steps: [1],
            beforeRun: async budgets => await budgets.ReserveTokensAsync("t", null, null, 5000, TestContext.Current.CancellationToken));

        Assert.False(outcome.Backend.Started);
        Assert.Equal(AgentRunEventType.BudgetExceeded, outcome.Events.Last().Type);
    }

    [Fact]
    public async Task TheHeadroomReadSubtractsHoldsFromTheLowestApplicableTokenBudget()
    {
        var token = TestContext.Current.CancellationToken;
        var sessions = new InMemoryChatStore();
        var budgetStore = new InMemoryBudgetStore();
        var budgets = new BudgetService(budgetStore, new InMemoryEmbeddingUsageStore());
        await budgetStore.UpsertAsync(new LariBudget(Guid.NewGuid(), "t", LimitType: BudgetLimitType.Tokens, Limit: 9000), token);
        await budgetStore.UpsertAsync(new LariBudget(Guid.NewGuid(), "t", UserId: "other", LimitType: BudgetLimitType.Tokens, Limit: 10), token);
        await budgetStore.UpsertAsync(new LariBudget(Guid.NewGuid(), "t", LimitType: BudgetLimitType.Currency, Limit: 1.5m, Currency: "USD"), token);
        await budgets.ReserveTokensAsync("t", null, null, 1000, token);

        var headroom = await budgets.GetHeadroomAsync("t", "user", "agent", token);

        Assert.Equal(8000, headroom.Tokens);
        Assert.Equal(1.5m, headroom.Usd);
    }

    [Fact]
    public void ContainmentPolicyStillRefusesALimitedBudgetForAProfileThatOnlyCapsFromTheBudget()
    {
        var profile = new CliExecutionProfile("p", "t", AgentExecutionKinds.OpenCode, "1", true,
            [new CliProviderConnection("c", "openai", "1", true, ["m"])]) { CapFromBudget = true };
        var options = new CliAgentOptions { BudgetPolicy = CliBudgetPolicy.RequireContainment };
        var resolver = new CatalogCliExecutionPlanResolver(new CliExecutionCatalog([profile]), new NoProcessFactory(), options);
        var agent = AgentDefinitions.CreateDefault("a", "d") with
        {
            ExecutionKind = AgentExecutionKinds.OpenCode, ExecutionProfileId = "p", ProviderConnectionId = "c", ModelId = "m"
        };
        var context = new AgentExecutionContext(agent, new AgentRunRequest(agent.Id, "hi") { TenantId = "t" }, AgentRunId.Create(), RuntimeLimits.Default);

        var containment = resolver.Assess(context);

        Assert.True(containment.Required);
        Assert.False(containment.Provided);
        Assert.True(containment.CapFromBudget);
    }
}
