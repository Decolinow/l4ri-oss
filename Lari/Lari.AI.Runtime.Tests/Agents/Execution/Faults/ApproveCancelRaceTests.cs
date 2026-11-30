using Lari.AI.Core.Runs.Domain;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

/// <summary>An approve-and-resume and a cancel that arrive together must end the run once.</summary>
public sealed class ApproveCancelRaceTests
{
    [Fact]
    public async Task ApproveAndCancelRace_OneHundredTimes_EndsOnceAndInvokesNothingAfterCancelled()
    {
        var token = TestContext.Current.CancellationToken;
        var cancelled = 0;
        var completed = 0;
        for (var i = 0; i < 100; i++)
        {
            var harness = new FaultHarness([ScriptedTurn.Calls(("SecretTool", "call-1", null)), ScriptedTurn.Text("done")]);
            await harness.RunToEndAsync(token);
            Assert.Equal(AgentRunState.WaitingForApproval, (await harness.GetRunAsync())!.State);
            await harness.Runtime.ApproveToolAsync(harness.RunId, string.Empty, "call-1", decidedBy: "approver-1", cancellationToken: token);

            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = Task.Run(async () =>
            {
                await start.Task;
                try
                {
                    await harness.Runtime.ResumeAsync(harness.RunId, string.Empty, token).ToListAsync(token);
                }
                catch (InvalidOperationException)
                {
                    // The other caller claimed the run first.
                }
            }, token);
            var cancel = Task.Run(async () =>
            {
                await start.Task;
                try
                {
                    await harness.Runtime.CancelWaitingRunAsync(harness.RunId, string.Empty, token);
                }
                catch (InvalidOperationException)
                {
                    // The other caller claimed the run first.
                }
            }, token);
            start.SetResult();
            await Task.WhenAll(resume, cancel);

            var run = await harness.GetRunAsync();
            RunInvariants.AssertHold(harness.EventBus.Published, run);
            if (run!.State == AgentRunState.Cancelled)
            {
                cancelled++;
                Assert.Empty(harness.Invoker.Invoked);
            }
            else
            {
                completed++;
                Assert.Equal(AgentRunState.Completed, run.State);
            }
        }

        Assert.Equal(100, cancelled + completed);
    }
}
