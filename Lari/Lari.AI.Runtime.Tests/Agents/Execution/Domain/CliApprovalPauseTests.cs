using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Conversations.Domain;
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
/// A CLI attempt that asks for an operation that needs approval ends, the run waits in WaitingForApproval, and the
/// decision starts a new attempt on the same run.
/// </summary>
public sealed class CliApprovalPauseTests : IDisposable
{
    private const string Tenant = "t";
    private const string User = "user-1";
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "lari-pause-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryRunStore _runs = new();
    private readonly InMemoryChatStore _chat = new();
    private readonly InMemoryEmbeddingUsageStore _ledger = new();
    private readonly ManualClock _clock = new();
    private readonly InMemoryCliApprovalStore _approvals;
    private readonly AgentDefinition _agent;
    private readonly InMemoryAgentRegistry _registry = new();
    private Guid _sessionId;

    public CliApprovalPauseTests()
    {
        Directory.CreateDirectory(_workspace);
        _approvals = new InMemoryCliApprovalStore(_clock);
        _agent = AgentDefinitions.CreateDefault("cli", "d") with { ExecutionKind = AgentExecutionKinds.Codex };
        _registry.Register(_agent);
    }

    public void Dispose() { try { Directory.Delete(_workspace, true); } catch (IOException) { } }

    /// <summary>
    /// Behaves like the CLI backend around the workspace gateway: it asks for a write, and the first request of an attempt that
    /// needs approval pauses the attempt. A repeated, approved request is consumed and runs.
    /// </summary>
    private sealed class ApprovalCliBackend(string workspace, InMemoryCliApprovalStore approvals, bool changePathEveryAttempt = false, bool repeatAfterRejection = false)
        : IAgentExecutionBackend
    {
        public string ExecutionKind => AgentExecutionKinds.Codex;
        public List<string> Prompts { get; } = [];
        public List<string> SystemPrompts { get; } = [];
        public List<int> HistoryCounts { get; } = [];

        public async IAsyncEnumerable<string> ExecuteAsync(AgentExecutionContext context,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Prompts.Add(context.Request.Input);
            SystemPrompts.Add(context.Agent.SystemPrompt);
            HistoryCounts.Add(context.History.Count);
            context.Usage!.Report(new TokenUsage(10, 5));
            if (context.Request.Input.Contains("rejected", StringComparison.Ordinal) && !repeatAfterRejection)
            {
                yield return "continued without the file";
                yield break;
            }

            var gateway = new CliWorkspaceToolGateway(new CliAllowedWorkspaceGateway(), workspace, new CliWorkspaceOptions { Enabled = true }, approvals,
                Tenant, User, context.Request.SessionId ?? string.Empty, "p\n1", context.Usage, context.RunId.Value);
            var path = changePathEveryAttempt ? $"notes-{Prompts.Count}.txt" : "notes.txt";
            var outcome = await gateway.CallAsync("workspace_write_file",
                JsonSerializer.Serialize(new { path, content = "secret-file-content" }), cancellationToken);
            if (context.Usage.Pause is not null) throw new CliAttemptPausedException();
            yield return outcome.IsError ? "failed: " + outcome.Text : "wrote the file";
            await Task.CompletedTask;
        }
    }

    private InMemoryAgentRuntime Runtime(ApprovalCliBackend backend, IBudgetService? budgets = null, int maxPauses = 5, InMemoryCliApprovalStore? approvals = null) =>
        new(agentRegistry: _registry, sessionStore: _chat, messageStore: _chat, runStore: _runs, ledgerWriter: UsageLedgerWriter.Over(_ledger),
            budgetService: budgets, executionBackends: [backend], cliApprovalStore: approvals ?? _approvals, maxCliApprovalPauses: maxPauses);

    private async Task<AgentRunRequest> RequestAsync(Guid runId)
    {
        _sessionId = Guid.CreateVersion7();
        await _chat.UpsertAsync(new ChatSession(_sessionId, Tenant, DateTimeOffset.UtcNow, User), TestContext.Current.CancellationToken);
        return new AgentRunRequest(_agent.Id, "please write the notes")
        {
            TenantId = Tenant, UserId = User, SessionId = _sessionId.ToString(), RunId = runId
        };
    }

    private async Task<List<AgentRunEvent>> StartPausedRunAsync(InMemoryAgentRuntime runtime, Guid runId) =>
        await runtime.RunAsync(await RequestAsync(runId), TestContext.Current.CancellationToken)
            .ToListAsync(TestContext.Current.CancellationToken);

    private static string PendingCallId(IEnumerable<AgentRunEvent> events) =>
        JsonSerializer.SerializeToElement(Assert.Single(events, e => e.Type == AgentRunEventType.ApprovalRequested).Data)
            .GetProperty("toolCallId").GetString()!;

    private static readonly AgentRunEventType[] Terminals =
        [AgentRunEventType.RunCompleted, AgentRunEventType.RunFailed, AgentRunEventType.RunCancelled, AgentRunEventType.BudgetExceeded];

    private Task<AgentRun?> RunAsync(Guid runId) =>
        _runs.GetAsync(new AgentRunId(runId), Tenant, TestContext.Current.CancellationToken).AsTask();

    [Fact]
    public async Task AnOperationThatNeedsApprovalParksTheRunWithOneApprovalEventAndNoContent()
    {
        var runId = Guid.CreateVersion7();
        var events = await StartPausedRunAsync(Runtime(new ApprovalCliBackend(_workspace, _approvals)), runId);

        var approval = Assert.Single(events, e => e.Type == AgentRunEventType.ApprovalRequested);
        var data = JsonSerializer.Serialize(approval.Data);
        Assert.DoesNotContain("secret-file-content", data);
        Assert.DoesNotContain("arguments", data, StringComparison.OrdinalIgnoreCase);
        var record = Assert.Single(await _approvals.ListAsync(Tenant, User, TestContext.Current.CancellationToken));
        Assert.Equal(record.Id.ToString("D"), PendingCallId(events));
        Assert.Equal(runId, record.RunId);
        Assert.DoesNotContain(events, e => Terminals.Contains(e.Type));
        var run = await RunAsync(runId);
        Assert.Equal(AgentRunState.WaitingForApproval, run!.State);
        Assert.Equal(record.Id, run.ToolCallCheckpoint!.CliApprovalId);
        Assert.Equal(1, run.ToolCallCheckpoint.CliPauseCount);
        Assert.False(File.Exists(Path.Combine(_workspace, "notes.txt")));
    }

    [Fact]
    public async Task ApprovingResumesTheSameRunWritesTheFileOnceAndKeepsTwoUsageRecords()
    {
        var token = TestContext.Current.CancellationToken;
        var runId = Guid.CreateVersion7();
        var backend = new ApprovalCliBackend(_workspace, _approvals);
        var runtime = Runtime(backend);
        var first = await StartPausedRunAsync(runtime, runId);
        var callId = PendingCallId(first);

        await runtime.ApproveToolAsync(new AgentRunId(runId), Tenant, callId, "admin", token);
        var resumed = await runtime.ResumeAsync(new AgentRunId(runId), Tenant, token).ToListAsync(token);

        Assert.Equal("secret-file-content", File.ReadAllText(Path.Combine(_workspace, "notes.txt")));
        Assert.Contains(resumed, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.Single(resumed, e => Terminals.Contains(e.Type));
        // The resumed CLI attempt ends with its own answer on the completion event, the text the chat stores for it.
        var completionData = JsonSerializer.SerializeToElement(resumed.Single(e => e.Type == AgentRunEventType.RunCompleted).Data);
        Assert.Equal("wrote the file", completionData.GetProperty("output").GetString());
        Assert.False(completionData.GetProperty("outputTruncated").GetBoolean());
        Assert.All(resumed, e => Assert.Equal(runId, e.RunId.Value));
        Assert.Equal(CliApprovalResumeText.Approved(Assert.Single(await _approvals.ListAsync(Tenant, User, token)).Summary), backend.Prompts[1]);
        Assert.Equal(CliApprovalState.Consumed, Assert.Single(await _approvals.ListAsync(Tenant, User, token)).State);
        Assert.Equal(2, (await _ledger.ListAsync(Tenant, cancellationToken: token)).Count);
        Assert.Equal(AgentRunState.Completed, (await RunAsync(runId))!.State);
        // The partial output of the paused attempt is part of the conversation the next attempt sees.
        Assert.True(backend.HistoryCounts[1] > backend.HistoryCounts[0]);
    }

    [Fact]
    public async Task ADraftUnderTestIsStillTheDraftAfterAnApproval()
    {
        var token = TestContext.Current.CancellationToken;
        var runId = Guid.CreateVersion7();
        var drafts = new AgentDraftStore();
        var draft = _agent with { VersionId = AgentDraftVersions.Create(), SystemPrompt = "Draft rules." };
        drafts.Add(Tenant, User, draft);
        var backend = new ApprovalCliBackend(_workspace, _approvals);
        var runtime = new InMemoryAgentRuntime(
            agentRegistry: new AgentOverlayRegistry(_registry, new InMemoryAgentOverrideStore(), drafts),
            sessionStore: _chat, messageStore: _chat, runStore: _runs, ledgerWriter: UsageLedgerWriter.Over(_ledger),
            executionBackends: [backend], cliApprovalStore: _approvals, maxCliApprovalPauses: 5);
        var request = (await RequestAsync(runId)) with { VersionId = draft.VersionId };
        var callId = PendingCallId(await runtime.RunAsync(request, token).ToListAsync(token));

        await runtime.ApproveToolAsync(new AgentRunId(runId), Tenant, callId, "admin", token);
        await runtime.ResumeAsync(new AgentRunId(runId), Tenant, token).ToListAsync(token);

        Assert.Equal(["Draft rules.", "Draft rules."], backend.SystemPrompts);
    }

    [Fact]
    public async Task RejectingLeavesTheFileUnwrittenAndTheNextAttemptReceivesTheRejectionText()
    {
        var token = TestContext.Current.CancellationToken;
        var runId = Guid.CreateVersion7();
        var backend = new ApprovalCliBackend(_workspace, _approvals);
        var runtime = Runtime(backend);
        var callId = PendingCallId(await StartPausedRunAsync(runtime, runId));

        await runtime.RejectToolAsync(new AgentRunId(runId), Tenant, callId, decidedBy: "admin", cancellationToken: token);
        var resumed = await runtime.ResumeAsync(new AgentRunId(runId), Tenant, token).ToListAsync(token);

        Assert.False(File.Exists(Path.Combine(_workspace, "notes.txt")));
        Assert.Contains("was rejected. Do not repeat it", backend.Prompts[1]);
        Assert.Contains(resumed, e => e.Type == AgentRunEventType.RunCompleted);
    }

    [Fact]
    public async Task ADecisionAndResumeOnAnotherRuntimeInstanceOverTheSameStoresStillWork()
    {
        var token = TestContext.Current.CancellationToken;
        var runId = Guid.CreateVersion7();
        var callId = PendingCallId(await StartPausedRunAsync(Runtime(new ApprovalCliBackend(_workspace, _approvals)), runId));

        var restarted = Runtime(new ApprovalCliBackend(_workspace, _approvals));
        await restarted.ApproveToolAsync(new AgentRunId(runId), Tenant, callId, "admin", token);
        var resumed = await restarted.ResumeAsync(new AgentRunId(runId), Tenant, token).ToListAsync(token);

        Assert.Contains(resumed, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.True(File.Exists(Path.Combine(_workspace, "notes.txt")));
    }

    [Fact]
    public async Task AResumeBeforeAnyDecisionKeepsTheRunWaiting()
    {
        var token = TestContext.Current.CancellationToken;
        var runId = Guid.CreateVersion7();
        var runtime = Runtime(new ApprovalCliBackend(_workspace, _approvals));
        await StartPausedRunAsync(runtime, runId);

        var repeated = await runtime.ResumeAsync(new AgentRunId(runId), Tenant, token).ToListAsync(token);

        Assert.Single(repeated, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.Equal(AgentRunState.WaitingForApproval, (await RunAsync(runId))!.State);
    }

    [Fact]
    public async Task MorePausesThanTheLimitFailTheRunWithOneTerminalEvent()
    {
        var token = TestContext.Current.CancellationToken;
        var runId = Guid.CreateVersion7();
        var backend = new ApprovalCliBackend(_workspace, _approvals, changePathEveryAttempt: true);
        var runtime = Runtime(backend, maxPauses: 1);
        var callId = PendingCallId(await StartPausedRunAsync(runtime, runId));

        await runtime.ApproveToolAsync(new AgentRunId(runId), Tenant, callId, "admin", token);
        var second = await runtime.ResumeAsync(new AgentRunId(runId), Tenant, token).ToListAsync(token);

        Assert.Equal(AgentRunEventType.RunFailed, Assert.Single(second, e => Terminals.Contains(e.Type)).Type);
        Assert.DoesNotContain(second, e => e.Type == AgentRunEventType.ApprovalRequested);
        Assert.Equal(AgentRunState.Failed, (await RunAsync(runId))!.State);
    }

    [Fact]
    public async Task CancellingAWaitingRunEndsItAndRevokesThePendingApproval()
    {
        var token = TestContext.Current.CancellationToken;
        var runId = Guid.CreateVersion7();
        var runtime = Runtime(new ApprovalCliBackend(_workspace, _approvals));
        var callId = PendingCallId(await StartPausedRunAsync(runtime, runId));

        await runtime.CancelWaitingRunAsync(new AgentRunId(runId), Tenant, token);

        Assert.Equal(AgentRunState.Cancelled, (await RunAsync(runId))!.State);
        Assert.Equal(CliApprovalState.Revoked, Assert.Single(await _approvals.ListAsync(Tenant, User, token)).State);
        Assert.Null(await _approvals.DecideAsync(Guid.Parse(callId), Tenant, true, "admin", token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.ApproveToolAsync(new AgentRunId(runId), Tenant, callId, "admin", token));
    }

    [Fact]
    public async Task AnApprovalThatExpiredWhileTheRunWaitedEndsTheRunWhenTheNextDecisionSeesIt()
    {
        var token = TestContext.Current.CancellationToken;
        var runId = Guid.CreateVersion7();
        var runtime = Runtime(new ApprovalCliBackend(_workspace, _approvals));
        var events = await StartPausedRunAsync(runtime, runId);
        var callId = PendingCallId(events);

        _clock.Advance(TimeSpan.FromHours(2));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.ApproveToolAsync(new AgentRunId(runId), Tenant, callId, "admin", token));

        Assert.Contains("expired", error.Message);
        var run = await RunAsync(runId);
        Assert.Equal(AgentRunState.Failed, run!.State);
    }

    [Fact]
    public async Task AnExpiredApprovalSeenByAResumeEndsTheRunWithASingleFailureEvent()
    {
        var token = TestContext.Current.CancellationToken;
        var runId = Guid.CreateVersion7();
        var runtime = Runtime(new ApprovalCliBackend(_workspace, _approvals));
        await StartPausedRunAsync(runtime, runId);

        _clock.Advance(TimeSpan.FromHours(2));
        var resumed = await runtime.ResumeAsync(new AgentRunId(runId), Tenant, token).ToListAsync(token);

        Assert.Equal(AgentRunEventType.RunFailed, Assert.Single(resumed, e => Terminals.Contains(e.Type)).Type);
        Assert.Equal(AgentRunState.Failed, (await RunAsync(runId))!.State);
    }

    [Fact]
    public async Task AnApprovalRevokedOutsideTheRuntimeEndsTheRunInsteadOfLeavingItWaiting()
    {
        var token = TestContext.Current.CancellationToken;
        var runId = Guid.CreateVersion7();
        var runtime = Runtime(new ApprovalCliBackend(_workspace, _approvals));
        var callId = PendingCallId(await StartPausedRunAsync(runtime, runId));

        await _approvals.RevokeAsync(Guid.Parse(callId), Tenant, "admin", token);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runtime.ApproveToolAsync(new AgentRunId(runId), Tenant, callId, "admin", token));

        Assert.Contains("revoked", error.Message);
        Assert.Equal(AgentRunState.Failed, (await RunAsync(runId))!.State);
    }

    [Fact]
    public async Task AnApprovalDecidedOnTheRecordAloneIsFollowedByTheResume()
    {
        var token = TestContext.Current.CancellationToken;
        var runId = Guid.CreateVersion7();
        var backend = new ApprovalCliBackend(_workspace, _approvals);
        var runtime = Runtime(backend);
        var callId = PendingCallId(await StartPausedRunAsync(runtime, runId));

        // Decided without the runtime, for example by an older client of the approval endpoints.
        await _approvals.DecideAsync(Guid.Parse(callId), Tenant, true, "admin", token);
        var resumed = await runtime.ResumeAsync(new AgentRunId(runId), Tenant, token).ToListAsync(token);

        Assert.Contains(resumed, e => e.Type == AgentRunEventType.RunCompleted);
        Assert.True(File.Exists(Path.Combine(_workspace, "notes.txt")));
    }

    [Fact]
    public async Task AnApprovalThatCannotBeFoundNeverEndsTheRun()
    {
        var token = TestContext.Current.CancellationToken;
        var runId = Guid.CreateVersion7();
        var runtime = Runtime(new ApprovalCliBackend(_workspace, _approvals));
        var callId = PendingCallId(await StartPausedRunAsync(runtime, runId));

        // The same run seen by a runtime whose approval store does not hold the record.
        var other = Runtime(new ApprovalCliBackend(_workspace, _approvals), approvals: new InMemoryCliApprovalStore(_clock));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            other.ApproveToolAsync(new AgentRunId(runId), Tenant, callId, "admin", token));

        Assert.Equal(AgentRunState.WaitingForApproval, (await RunAsync(runId))!.State);
    }

    [Fact]
    public async Task ABudgetThatIsExhaustedAtResumeRefusesTheRunAndTheHoldWasReleasedAtThePause()
    {
        var token = TestContext.Current.CancellationToken;
        var budgetStore = new InMemoryBudgetStore();
        await budgetStore.UpsertAsync(new LariBudget(Guid.NewGuid(), Tenant, LimitType: BudgetLimitType.Tokens, Limit: 1000), token);
        var budgets = new BudgetService(budgetStore, _ledger);
        var runId = Guid.CreateVersion7();
        var backend = new ApprovalCliBackend(_workspace, _approvals);
        var runtime = Runtime(backend, budgets);
        var callId = PendingCallId(await StartPausedRunAsync(runtime, runId));

        // A hold left behind by the paused attempt would make this reservation fail.
        var other = await budgets.ReserveTokensAsync(Tenant, null, null, 980, token);
        await runtime.ApproveToolAsync(new AgentRunId(runId), Tenant, callId, "admin", token);
        var resumed = await runtime.ResumeAsync(new AgentRunId(runId), Tenant, token).ToListAsync(token);
        await budgets.ReleaseReservationAsync(other, token);

        Assert.Contains(resumed, e => e.Type == AgentRunEventType.BudgetExceeded);
        Assert.Equal(AgentRunState.Failed, (await RunAsync(runId))!.State);
        Assert.False(File.Exists(Path.Combine(_workspace, "notes.txt")));
    }

    [Fact]
    public async Task APausedAttemptThatNamedAnExternalSessionKeepsItForTheResume()
    {
        var token = TestContext.Current.CancellationToken;
        var (executable, arguments) = FakeCli.Script(
            "[Console]::Out.WriteLine('{\"type\":\"thread.started\",\"thread_id\":\"thread-1\"}'); "
            + "[Console]::Out.WriteLine('{\"type\":\"item.completed\",\"item\":{\"id\":\"i1\",\"type\":\"agent_message\",\"text\":\"ready\"}}'); Start-Sleep -Seconds 60",
            "cat > /dev/null; printf '%s\\n' '{\"type\":\"thread.started\",\"thread_id\":\"thread-1\"}'; "
            + "printf '%s\\n' '{\"type\":\"item.completed\",\"item\":{\"id\":\"i1\",\"type\":\"agent_message\",\"text\":\"ready\"}}'; sleep 60");
        (string? ExternalId, bool Succeeded)? completed = null;
        var plan = new CliExecutionPlan(executable, arguments, Path.GetTempPath(), FakeCli.Environment(), "prompt", TimeSpan.FromSeconds(60))
        {
            Completed = (id, succeeded) =>
            {
                completed = (id, succeeded);
                return ValueTask.CompletedTask;
            }
        };
        var backend = new CliAgentExecutionBackend(AgentExecutionKinds.Codex,
            new CliExecutionRunner(new CliProcessSupervisor()), new StaticPlanResolver(plan));
        var usage = new AgentExecutionUsage();
        var context = new AgentExecutionContext(_agent, new AgentRunRequest(_agent.Id, "prompt") { TenantId = Tenant },
            AgentRunId.Create(), RuntimeLimits.Default) { Usage = usage };

        var started = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<CliAttemptPausedException>(async () =>
        {
            await foreach (var text in backend.ExecuteAsync(context, token))
            {
                // The CLI named its session before this text, so the pause finds it.
                Assert.Equal("ready", text);
                usage.RequestPause(Guid.NewGuid(), "workspace_write_file", "write notes.txt");
            }
        });

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(30), "the pause must end the process instead of waiting for it");
        Assert.Equal(("thread-1", true), completed);
    }

    private sealed class StaticPlanResolver(CliExecutionPlan plan) : ICliExecutionPlanResolver
    {
        public ValueTask<CliExecutionPlan> ResolveAsync(AgentExecutionContext context, CancellationToken cancellationToken) => ValueTask.FromResult(plan);
    }

    [Fact]
    public void TheFirstPauseRequestOfAnAttemptWinsAndTheHandlerRunsOnce()
    {
        var usage = new AgentExecutionUsage();
        var calls = 0;
        usage.OnPause(() => calls++);
        var first = Guid.NewGuid();

        usage.RequestPause(first, "workspace_write_file", "write a");
        usage.RequestPause(Guid.NewGuid(), "workspace_run_command", "run b");

        Assert.Equal(first, usage.Pause!.ApprovalId);
        Assert.Equal(1, calls);
    }
}
