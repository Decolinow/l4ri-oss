using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

public sealed class ToolStepTests
{
    private const string StepType = "tool-call";

    [Fact]
    public async Task CancelledToolStep_IsRecordedAsCompleted()
    {
        // The run is cancelled inside the tool. The write that records the step must not use the cancelled token,
        // or the step stays begun and every later attempt is told that it is already in progress.
        using var cancellation = new CancellationTokenSource();
        var harness = new FaultHarness([], mode: AgentRunExecutionMode.Deterministic, input: "tool-seq:SafeTool");
        harness.Invoker.Behaviour = async token =>
        {
            await cancellation.CancelAsync();
            await Task.Delay(Timeout.Infinite, token);
        };

        await harness.RunToEndAsync(cancellation.Token);

        var step = await harness.StepStore.GetAsync(harness.RunId, StepType, "SafeTool", CancellationToken.None);
        Assert.NotNull(step);
        Assert.True(step.Completed);
        Assert.True(step.IsError);
        Assert.Equal(AgentRunState.Cancelled, (await harness.GetRunAsync())!.State);
    }

    [Fact]
    public async Task TimedOutToolStep_IsRecordedAsCompleted()
    {
        var harness = new FaultHarness(
            [],
            new RuntimeLimits(MaxIndividualToolDuration: TimeSpan.FromMilliseconds(50)),
            AgentRunExecutionMode.Deterministic,
            input: "tool-seq:SafeTool");
        harness.Invoker.Behaviour = token => Task.Delay(Timeout.Infinite, token);

        await harness.RunToEndAsync(TestContext.Current.CancellationToken);

        var step = await harness.StepStore.GetAsync(harness.RunId, StepType, "SafeTool", CancellationToken.None);
        Assert.NotNull(step);
        Assert.True(step.Completed);
        Assert.True(step.IsError);
    }

    [Fact]
    public async Task PlanStep_RepeatedToolWithDifferentArguments_RunsTwice()
    {
        // Every step of a plan has its own tool-use id, which is also its idempotency key, so a deliberate repeat is not
        // answered from the first step's result.
        var harness = new FaultHarness(
            [],
            mode: AgentRunExecutionMode.Deterministic,
            input: "tool-seq:SafeTool|{\"a\":1},SafeTool|{\"a\":2}");

        await harness.RunToEndAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["SafeTool", "SafeTool#2"], harness.Invoker.Invoked);
        Assert.True((await harness.StepStore.GetAsync(harness.RunId, StepType, "SafeTool", CancellationToken.None))!.Completed);
        Assert.True((await harness.StepStore.GetAsync(harness.RunId, StepType, "SafeTool#2", CancellationToken.None))!.Completed);
        Assert.Equal(AgentRunState.Completed, (await harness.GetRunAsync())!.State);
    }
}
