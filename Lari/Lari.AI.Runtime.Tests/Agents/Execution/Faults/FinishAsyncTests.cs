using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

public sealed class FinishAsyncTests
{
    private static FaultHarness NewHarness() => new([]);

    [Fact]
    public async Task FinishAsync_CalledTwice_PublishesOneTerminalEvent()
    {
        var harness = NewHarness();
        await harness.SeedRunAsync(AgentRunState.Running);

        var first = await harness.Runtime.FinishAsync(
            harness.RunId, string.Empty, AgentRunState.Cancelled, AgentRunEventType.RunCancelled, "cancelled", "Cancellation requested");
        var second = await harness.Runtime.FinishAsync(
            harness.RunId, string.Empty, AgentRunState.Cancelled, AgentRunEventType.RunCancelled, "cancelled", "Cancellation requested");

        Assert.NotNull(first);
        Assert.Null(second);
        Assert.Single(harness.EventBus.Published, e => e.Type == AgentRunEventType.RunCancelled);
        Assert.Equal(AgentRunState.Cancelled, (await harness.GetRunAsync())!.State);
    }

    [Fact]
    public async Task FinishAsync_ClearsTheToolCallCheckpoint()
    {
        var harness = NewHarness();
        await harness.SeedRunAsync(AgentRunState.WaitingForApproval);
        await harness.RunStore.SetToolCallCheckpointAsync(
            harness.RunId,
            new ToolCallCheckpoint([new ToolCallCheckpointEntry("call-1", "SecretTool", "{}")], [], WaitingForApprovalCallId: "call-1"),
            CancellationToken.None);

        await harness.Runtime.FinishAsync(
            harness.RunId, string.Empty, AgentRunState.Cancelled, AgentRunEventType.RunCancelled, "cancelled", "Cancellation requested");

        var run = (await harness.GetRunAsync())!;
        Assert.Equal(AgentRunState.Cancelled, run.State);
        Assert.Null(run.ToolCallCheckpoint);
    }

    [Fact]
    public async Task FinishAsync_ForARunThatIsAlreadyTerminal_ReturnsNull()
    {
        var harness = NewHarness();
        await harness.SeedRunAsync(AgentRunState.Completed);

        var result = await harness.Runtime.FinishAsync(
            harness.RunId, string.Empty, AgentRunState.Failed, AgentRunEventType.RunFailed, "late failure", "late failure");

        Assert.Null(result);
        Assert.Empty(harness.EventBus.Published);
        Assert.Equal(AgentRunState.Completed, (await harness.GetRunAsync())!.State);
    }

    [Fact]
    public async Task FinishAsync_WhenTheTransitionIsIllegal_FallsBackToFailed()
    {
        // A run that never started has no clock, so it cannot time out; it ends Failed instead.
        var harness = NewHarness();
        await harness.SeedRunAsync(AgentRunState.Created);

        var result = await harness.Runtime.FinishAsync(
            harness.RunId, string.Empty, AgentRunState.TimedOut, AgentRunEventType.RunFailed, "timed out", "timed out");

        Assert.NotNull(result);
        Assert.Equal(AgentRunEventType.RunFailed, result.Type);
        Assert.Equal(AgentRunState.Failed, (await harness.GetRunAsync())!.State);
        Assert.Single(harness.EventBus.Published, e => e.Type == AgentRunEventType.RunFailed);
    }

    [Fact]
    public async Task FinishAsync_UsesTheNextSequenceAfterTheEventsAlreadyPublished()
    {
        var harness = NewHarness();
        await harness.SeedRunAsync(AgentRunState.Running);
        await harness.EventBus.PublishAsync(
            new AgentRunEvent(AgentRunEventType.RunStarted, "started", DateTimeOffset.UtcNow) { RunId = harness.RunId, Sequence = 7 },
            CancellationToken.None);

        var result = await harness.Runtime.FinishAsync(
            harness.RunId, string.Empty, AgentRunState.Failed, AgentRunEventType.RunFailed, "failed", "failed");

        Assert.Equal(8, result!.Sequence);
    }
}
