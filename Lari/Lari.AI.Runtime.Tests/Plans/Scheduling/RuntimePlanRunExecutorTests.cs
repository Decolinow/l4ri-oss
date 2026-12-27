using System.Runtime.CompilerServices;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Plans.Scheduling;
using Lari.AI.Runtime.Tests.Plans.Planning;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Plans.Scheduling;

public sealed class RuntimePlanRunExecutorTests
{
    [Fact]
    public async Task A_provider_rate_limit_before_the_run_is_recorded_is_retryable_and_is_not_a_budget_stop()
    {
        var runtime = new Mock<IAgentRuntime>();
        runtime.Setup(r => r.RunAsync(It.IsAny<AgentRunRequest>(), It.IsAny<CancellationToken>())).Returns(RateLimited(TestContext.Current.CancellationToken));
        await using var services = new ServiceCollection()
            .AddSingleton<IAgentRegistry>(PlanTestKit.Agents())
            .AddSingleton(Mock.Of<IRunStore>())
            .AddSingleton(runtime.Object)
            .BuildServiceProvider();
        var executor = new RuntimePlanRunExecutor(services, new PlanSchedulingOptions());
        var task = new PlanTask("a", "a", "do a", PlanAssignee.Agent(PlanTestKit.Writer));
        var plan = new WorkPlan(WorkPlan.NewId(), "t1", "u1", "p", "goal", Guid.NewGuid(), DateTimeOffset.UtcNow) { Tasks = [task] };
        var runId = Guid.CreateVersion7();

        Assert.True(await executor.StartAsync(new PlanRunStart(plan, task, runId, "go"), TestContext.Current.CancellationToken));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var snapshot = await executor.ObserveAsync(plan, task, runId, limit.Token);
        while (snapshot.State == PlanRunState.Running)
        {
            await Task.Delay(20, limit.Token);
            snapshot = await executor.ObserveAsync(plan, task, runId, limit.Token);
        }

        Assert.Equal(PlanRunState.Failed, snapshot.State);
        Assert.True(snapshot.Retryable);
        Assert.False(snapshot.BudgetExceeded);
    }

    private static async IAsyncEnumerable<AgentRunEvent> RateLimited([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        if (!cancellationToken.IsCancellationRequested) throw new LariException(LariErrorCategory.RateLimited, "429");
        yield break;
    }
}
