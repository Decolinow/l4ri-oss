using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Faults;

/// <summary>
/// The fault-injection matrix. Each row drives the run loop through one failure and asserts the same
/// three invariants (see <see cref="RunInvariants"/>), plus the state and terminal event specific to the row.
/// A row is added by the change that makes it pass.
/// </summary>
public sealed class FaultMatrixTests
{
    public static TheoryData<string> Rows => new()
    {
        "text",
        "one-tool-call",
        "approval-pause",
        "cancelled-before-start",
        "store-decorators-are-transparent",
        "user-cancel-mid-stream",
        "model-stream-throws",
        "rate-limited",
        "event-bus-throws-on-tool-event",
        "run-time-limit",
        "resume-with-throwing-model",
        "resume-cancelled-mid-stream",
        "resume-time-limit",
        "run-store-fails-on-completion",
        "cancelled-token-at-completion",
        "plan-cancelled-between-tools",
        "cli-backend-throws",
        "cli-backend-cancelled",
        "two-calls-with-blank-ids",
        "two-calls-with-the-same-id",
        "tool-call-limit",
        "iteration-limit",
        "tool-call-limit-with-session",
        "model-stream-throws-after-a-tool-round",
        "hook-throws-on-run-completed",
        "hook-throws-on-tool-call-completed",
        "hook-hangs-on-output-delta"
    };

    private static Dictionary<string, object?> Args(int value) => new() { ["a"] = value };

    /// <summary>What a row expects: the final state and the type of the single terminal event (none while waiting).</summary>
    private sealed record Expectation(AgentRunState State, AgentRunEventType? TerminalEvent, string? Reason = null);

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Invariants_HoldFor(string row)
    {
        var token = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var runToken = token;
        Action<AgentRunEvent>? onEvent = null;
        var resumeAfterPause = false;
        Expectation expected;
        FaultHarness harness;

        switch (row)
        {
            case "text":
                harness = new FaultHarness([ScriptedTurn.Text("hello")]);
                expected = new(AgentRunState.Completed, AgentRunEventType.RunCompleted);
                break;
            case "one-tool-call":
                harness = new FaultHarness([ScriptedTurn.Calls(("SafeTool", "call-1", null)), ScriptedTurn.Text("done")]);
                expected = new(AgentRunState.Completed, AgentRunEventType.RunCompleted);
                break;
            case "approval-pause":
                harness = new FaultHarness([ScriptedTurn.Calls(("SecretTool", "call-1", null)), ScriptedTurn.Text("done")]);
                expected = new(AgentRunState.WaitingForApproval, null);
                break;
            case "cancelled-before-start":
                harness = new FaultHarness([ScriptedTurn.Text("never read")]);
                runToken = cancellation.Token;
                onEvent = runEvent =>
                {
                    if (runEvent.Type == AgentRunEventType.RunStarted)
                    {
                        cancellation.Cancel();
                    }
                };
                expected = new(AgentRunState.Cancelled, AgentRunEventType.RunCancelled);
                break;
            case "store-decorators-are-transparent":
                harness = new FaultHarness(
                    [ScriptedTurn.Calls(("SafeTool", "call-1", null)), ScriptedTurn.Text("done")],
                    runStorePlan: new FaultPlan(),
                    eventBusPlan: new FaultPlan(),
                    messageStorePlan: new FaultPlan(),
                    withSession: true);
                expected = new(AgentRunState.Completed, AgentRunEventType.RunCompleted);
                break;
            case "user-cancel-mid-stream":
                harness = new FaultHarness([ScriptedTurn.CancelAfter(1, cancellation)]);
                runToken = cancellation.Token;
                expected = new(AgentRunState.Cancelled, AgentRunEventType.RunCancelled);
                break;
            case "model-stream-throws":
                harness = new FaultHarness([ScriptedTurn.ThrowAfter(1, new InvalidOperationException("boom"))]);
                expected = new(AgentRunState.Failed, AgentRunEventType.RunFailed);
                break;
            case "rate-limited":
                harness = new FaultHarness([ScriptedTurn.RateLimited()]);
                expected = new(AgentRunState.Failed, AgentRunEventType.RunFailed);
                break;
            case "event-bus-throws-on-tool-event":
                // Publishes: RunStarted, ToolCallRequested, ToolCallStarted, then the fourth (ToolCallCompleted) fails.
                harness = new FaultHarness(
                    [ScriptedTurn.Calls(("SafeTool", "call-1", null)), ScriptedTurn.Text("done")],
                    eventBusPlan: new FaultPlan().FailOn(nameof(IRunEventBus.PublishAsync), 4));
                expected = new(AgentRunState.Failed, AgentRunEventType.RunFailed);
                break;
            case "run-time-limit":
                harness = new FaultHarness(
                    [ScriptedTurn.Hang()],
                    new RuntimeLimits(MaxExecutionDuration: TimeSpan.FromMilliseconds(100)));
                expected = new(AgentRunState.TimedOut, AgentRunEventType.RunFailed, "timed_out");
                break;
            case "resume-with-throwing-model":
                harness = new FaultHarness(
                    [ScriptedTurn.Calls(("SecretTool", "call-1", null)), ScriptedTurn.ThrowAfter(0, new InvalidOperationException("boom"))]);
                resumeAfterPause = true;
                expected = new(AgentRunState.Failed, AgentRunEventType.RunFailed);
                break;
            case "resume-cancelled-mid-stream":
                harness = new FaultHarness(
                    [ScriptedTurn.Calls(("SecretTool", "call-1", null)), ScriptedTurn.CancelAfter(1, cancellation)]);
                resumeAfterPause = true;
                runToken = cancellation.Token;
                expected = new(AgentRunState.Cancelled, AgentRunEventType.RunCancelled);
                break;
            case "resume-time-limit":
                // The short limit applies to the resumed leg only: under it the first leg could expire before it reached the
                // approval pause on a loaded machine, and the row would then fail for a reason that has nothing to do with it.
                harness = new FaultHarness(
                    [ScriptedTurn.Calls(("SecretTool", "call-1", null)), ScriptedTurn.Hang()],
                    resumeLimits: new RuntimeLimits(MaxExecutionDuration: TimeSpan.FromMilliseconds(100)));
                resumeAfterPause = true;
                expected = new(AgentRunState.TimedOut, AgentRunEventType.RunFailed, "timed_out");
                break;
            case "run-store-fails-on-completion":
                // The first completion fails; the supervisor ends the run with its second attempt, so one terminal event.
                harness = new FaultHarness(
                    [ScriptedTurn.Text("hello")],
                    runStorePlan: new FaultPlan().FailOn(nameof(IRunStore.CompleteAsync), 1));
                expected = new(AgentRunState.Failed, AgentRunEventType.RunFailed);
                break;
            case "cancelled-token-at-completion":
                harness = new FaultHarness(
                    [ScriptedTurn.Text("hello")],
                    runStorePlan: new FaultPlan().ThrowWhenTokenIsCancelled(true),
                    eventBusPlan: new FaultPlan().ThrowWhenTokenIsCancelled(true));
                runToken = cancellation.Token;
                onEvent = runEvent =>
                {
                    if (runEvent.Type == AgentRunEventType.OutputDeltaProduced)
                    {
                        cancellation.Cancel();
                    }
                };
                expected = new(AgentRunState.Cancelled, AgentRunEventType.RunCancelled);
                break;
            case "plan-cancelled-between-tools":
                harness = new FaultHarness(
                    [],
                    mode: AgentRunExecutionMode.Deterministic,
                    input: "tool-seq:SafeTool,SafeTool");
                harness.Invoker.OnInvoke = () => cancellation.Cancel();
                runToken = cancellation.Token;
                expected = new(AgentRunState.Cancelled, AgentRunEventType.RunCancelled);
                break;
            case "cli-backend-throws":
                harness = new FaultHarness([], backend: new ScriptedCliBackend(error: new InvalidOperationException("boom")));
                expected = new(AgentRunState.Failed, AgentRunEventType.RunFailed);
                break;
            case "cli-backend-cancelled":
                harness = new FaultHarness([], backend: new ScriptedCliBackend(cancelSource: cancellation));
                runToken = cancellation.Token;
                expected = new(AgentRunState.Cancelled, AgentRunEventType.RunCancelled);
                break;
            case "two-calls-with-blank-ids":
                harness = new FaultHarness(
                [
                    ScriptedTurn.Calls(("SafeTool", "", Args(1)), ("SafeTool", "", Args(2))),
                    ScriptedTurn.Text("done")
                ]);
                expected = new(AgentRunState.Completed, AgentRunEventType.RunCompleted);
                break;
            case "two-calls-with-the-same-id":
                harness = new FaultHarness(
                [
                    ScriptedTurn.Calls(("SafeTool", "dup", Args(1)), ("SafeTool", "dup", Args(2))),
                    ScriptedTurn.Text("done")
                ]);
                expected = new(AgentRunState.Completed, AgentRunEventType.RunCompleted);
                break;
            case "tool-call-limit":
                harness = new FaultHarness(
                    [ScriptedTurn.Calls(("SafeTool", "call-1", null), ("SafeTool", "call-2", null)), ScriptedTurn.Text("never read")],
                    new RuntimeLimits(MaxToolCalls: 1));
                expected = new(AgentRunState.Capped, AgentRunEventType.RunFailed, "tool_call_limit");
                break;
            case "iteration-limit":
                harness = new FaultHarness(
                    [
                        ScriptedTurn.Calls(("SafeTool", "call-1", null)),
                        ScriptedTurn.Calls(("SafeTool", "call-2", null)),
                        ScriptedTurn.Calls(("SafeTool", "call-3", null))
                    ],
                    new RuntimeLimits(MaxIterations: 2));
                expected = new(AgentRunState.Capped, AgentRunEventType.RunFailed, "iteration_limit");
                break;
            case "tool-call-limit-with-session":
                harness = new FaultHarness(
                    [ScriptedTurn.Calls(("SafeTool", "call-1", null), ("SafeTool", "call-2", null)), ScriptedTurn.Text("closing summary")],
                    new RuntimeLimits(MaxToolCalls: 1),
                    withSession: true);
                expected = new(AgentRunState.Capped, AgentRunEventType.RunFailed, "tool_call_limit");
                break;
            case "model-stream-throws-after-a-tool-round":
                harness = new FaultHarness(
                    [ScriptedTurn.Calls(("SafeTool", "call-1", null)), ScriptedTurn.ThrowAfter(0, new InvalidOperationException("boom"))],
                    withSession: true);
                expected = new(AgentRunState.Failed, AgentRunEventType.RunFailed);
                break;
            case "hook-throws-on-run-completed":
                harness = new FaultHarness(
                    [ScriptedTurn.Text("done")],
                    hookService: ScriptedHookService.ThrowingOn(AgentRunEventType.RunCompleted));
                expected = new(AgentRunState.Completed, AgentRunEventType.RunCompleted);
                break;
            case "hook-throws-on-tool-call-completed":
                harness = new FaultHarness(
                    [ScriptedTurn.Calls(("SafeTool", "call-1", null)), ScriptedTurn.Text("done")],
                    hookService: ScriptedHookService.ThrowingOn(AgentRunEventType.ToolCallCompleted));
                expected = new(AgentRunState.Completed, AgentRunEventType.RunCompleted);
                break;
            case "hook-hangs-on-output-delta":
                // The run must end by itself within seconds; the row's token is only the net if it does not.
                cancellation.CancelAfter(TimeSpan.FromSeconds(60));
                runToken = cancellation.Token;
                harness = new FaultHarness(
                    [ScriptedTurn.Text("done")],
                    hookService: ScriptedHookService.HangingOn(AgentRunEventType.OutputDeltaProduced),
                    hookTimeout: TimeSpan.FromMilliseconds(100));
                expected = new(AgentRunState.Completed, AgentRunEventType.RunCompleted);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(row), row, "Unknown row.");
        }

        if (resumeAfterPause)
        {
            // The first call pauses for approval under the test's own token; only the resume gets the row's token.
            await harness.RunToEndAsync(token);
            Assert.Equal(AgentRunState.WaitingForApproval, (await harness.GetRunAsync())!.State);
            await harness.ResumeToEndAsync("call-1", runToken, onEvent);
        }
        else
        {
            await harness.RunToEndAsync(runToken, onEvent);
        }

        var run = await harness.GetRunAsync();
        RunInvariants.AssertHold(harness.EventBus.Published, run);
        Assert.Equal(expected.State, run!.State);
        var terminalTypes = harness.EventBus.Published
            .Where(e => e.RunId == run.Id && e.Type is AgentRunEventType.RunCompleted or AgentRunEventType.RunFailed
                or AgentRunEventType.RunCancelled or AgentRunEventType.BudgetExceeded or AgentRunEventType.ContextLimitExceeded)
            .Select(e => e.Type)
            .ToList();
        if (expected.TerminalEvent is { } terminalEvent)
        {
            Assert.Equal([terminalEvent], terminalTypes);
            if (expected.Reason is { } reason)
            {
                var terminal = harness.EventBus.Published.Single(e => e.RunId == run.Id && e.Type == terminalEvent);
                Assert.Contains(reason, System.Text.Json.JsonSerializer.Serialize(terminal.Data), StringComparison.Ordinal);
            }
        }
        else
        {
            Assert.Empty(terminalTypes);
        }

        if (row == "tool-call-limit")
        {
            Assert.Null(run.ToolCallCheckpoint);
            Assert.Equal(["call-1"], harness.Invoker.Invoked);
        }

        if (row is "tool-call-limit-with-session" or "model-stream-throws-after-a-tool-round")
        {
            // Every tool call stored in the session has a stored result, so the next request is a valid conversation.
            var history = await harness.ChatStore.GetHistoryAsync(harness.SessionId, string.Empty, 50, token);
            var callIds = history.SelectMany(record => record.AIContents)
                .OfType<Microsoft.Extensions.AI.FunctionCallContent>().Select(call => call.CallId).Order().ToList();
            var results = history.SelectMany(record => record.AIContents)
                .OfType<Microsoft.Extensions.AI.FunctionResultContent>().ToList();
            Assert.Equal(callIds, results.Select(result => result.CallId).Order().ToList());
            if (row == "tool-call-limit-with-session")
            {
                // The call over the limit did not run but has a result, and the history ends with the closing answer.
                Assert.Equal(Microsoft.Extensions.AI.ChatRole.Assistant, history[^1].Role);
                Assert.Equal("closing summary", history[^1].Content);
                Assert.StartsWith("Not run: Run stopped: tool call limit (1) reached.", results.Single(result => result.CallId == "call-2").Result?.ToString());
            }
        }

        if (row is "two-calls-with-blank-ids" or "two-calls-with-the-same-id")
        {
            // Both calls run, each under its own id, and the model sees one result per call.
            Assert.Equal(2, harness.Invoker.Invoked.Count);
            Assert.Equal(2, harness.Invoker.Invoked.Distinct().Count());
            var resultIds = harness.Client.Requests[1]
                .SelectMany(message => message.Contents)
                .OfType<Microsoft.Extensions.AI.FunctionResultContent>()
                .Select(result => result.CallId)
                .ToList();
            Assert.Equal(2, resultIds.Count);
            Assert.Equal(2, resultIds.Distinct().Count());
        }
    }
}
