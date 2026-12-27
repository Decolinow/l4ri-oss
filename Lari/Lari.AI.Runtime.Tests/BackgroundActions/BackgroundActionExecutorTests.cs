using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Core.BackgroundActions.Ports;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

/// <summary>The executor: exclusive claims, revalidation at run time, at-most-once, retries, timeouts, redaction and the trail it leaves.</summary>
public class BackgroundActionExecutorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BackgroundHarness Harness(Action<BackgroundActionOptions>? configure = null)
    {
        var harness = new BackgroundHarness(configure);
        harness.AddTool("send_email");
        harness.AddTool("lookup", ToolRisk.ReadOnly, requiresApproval: false);
        return harness;
    }

    [Fact]
    public async Task AnApprovedAction_RunsTheToolOnce_RecordsTheResult_AndDropsTheArguments()
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync();

        var claimed = await h.Executor.ProcessAvailableAsync(Ct);

        Assert.Equal(1, claimed);
        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Succeeded, done.Status);
        Assert.Equal("done", done.Result);
        Assert.Equal(1, done.Attempts);
        Assert.NotNull(done.StartedAt);
        Assert.NotNull(done.FinishedAt);
        Assert.Null(done.ProtectedArguments);
        Assert.Null(done.LeaseOwner);
        Assert.Equal(1, h.Invoker.CountFor("send_email"));
        Assert.Equal("""{"to":"a@b.c"}""", Assert.Single(h.Invoker.Calls).Arguments);
    }

    [Fact]
    public async Task TheToolRunsWithTheOriginalTenantUserSessionAndRun_AndTheApproverIsRecorded()
    {
        var h = Harness();
        var runId = Guid.NewGuid();
        var (pending, _) = await h.RequestAsync(runId: runId, toolCallId: "call-7");
        await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "approver-9", Ct);

        await h.Executor.ProcessAvailableAsync(Ct);

        var call = Assert.Single(h.Invoker.Calls);
        Assert.Equal(BackgroundHarness.Tenant, call.TenantId);
        Assert.Equal(BackgroundHarness.User, call.UserId);
        Assert.Equal("session-1", call.SessionId);
        Assert.Equal(runId, call.RunId.Value);
        Assert.Equal("call-7", call.ToolUseId);
        Assert.True(call.ApprovalGranted);
        Assert.Equal("approver-9", call.ApprovedBy);
    }

    [Fact]
    public async Task AToolThatNeedsNoApproval_IsQueuedAtOnceAndRunByTheExecutor()
    {
        var h = Harness();
        var (action, _) = await h.RequestAsync("lookup", """{"to":"x"}""");
        Assert.Equal(BackgroundActionStatus.Approved, action.Status);
        Assert.Equal("system", action.DecidedBy);
        Assert.False(action.RequiresApproval);

        await h.Executor.ProcessAvailableAsync(Ct);

        Assert.Equal(BackgroundActionStatus.Succeeded, (await h.ReloadAsync(action)).Status);
        Assert.False(Assert.Single(h.Invoker.Calls).ApprovalGranted);
    }

    [Fact]
    public async Task APendingAction_IsNeverRun()
    {
        var h = Harness();
        var (pending, _) = await h.RequestAsync();

        await h.Executor.ProcessAvailableAsync(Ct);

        Assert.Equal(0, h.Invoker.CountFor("send_email"));
        Assert.Equal(BackgroundActionStatus.PendingApproval, (await h.ReloadAsync(pending)).Status);
    }

    [Fact]
    public async Task TwoExecutorsRacingForTheSameAction_RunItExactlyOnce()
    {
        var h = Harness();
        var gate = new TaskCompletionSource();
        h.Invoker.Handlers["send_email"] = async (ctx, _) =>
        {
            await gate.Task;
            return new ToolInvocationResult(ctx.ToolUseId, "sent");
        };
        var actions = new List<BackgroundAction>();
        for (var i = 0; i < 6; i++)
        {
            actions.Add(await h.RequestApprovedAsync());
        }

        var first = h.NewExecutor();
        var second = h.NewExecutor();
        var run1 = first.ProcessAvailableAsync(Ct);
        var run2 = second.ProcessAvailableAsync(Ct);
        await Task.Delay(300, Ct);
        gate.SetResult();
        var claimed = await Task.WhenAll(run1, run2);

        Assert.Equal(6, claimed.Sum());
        Assert.Equal(6, h.Invoker.CountFor("send_email"));
        foreach (var action in actions)
        {
            var done = await h.ReloadAsync(action);
            Assert.Equal(BackgroundActionStatus.Succeeded, done.Status);
            Assert.Equal(1, done.Attempts);
        }
    }

    [Fact]
    public async Task OnlyOneOfManyConcurrentClaimsOfOneActionWins()
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync();
        var executors = Enumerable.Range(0, 8).Select(_ => h.NewExecutor()).ToList();

        var results = await Task.WhenAll(executors.Select(e => Task.Run(() => e.ProcessAsync(action, Ct), Ct)));

        Assert.Single(results, claimed => claimed);
        Assert.Equal(1, h.Invoker.CountFor("send_email"));
    }

    // --- revalidation at execution time ---

    private static async Task AssertNotRunAsync(BackgroundHarness h, BackgroundAction action, string code, string? messagePart = null)
    {
        await h.Executor.ProcessAvailableAsync(Ct);
        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Failed, done.Status);
        Assert.Equal(code, done.ErrorCode);
        if (messagePart is not null)
        {
            Assert.Contains(messagePart, done.Error, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(0, h.Invoker.CountFor(action.ToolName));
        Assert.Null(done.ProtectedArguments);
    }

    [Fact]
    public async Task ADisabledOrRemovedTool_FailsTheActionWithoutRunningIt()
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync();
        h.Registry.Tools.Remove("send_email");

        await AssertNotRunAsync(h, action, "tool_unavailable");
    }

    [Fact]
    public async Task AToolWhoseModuleIsDisabledForTheTenant_FailsTheActionWithoutRunningIt()
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync();
        h.Registry.Hidden.Add((BackgroundHarness.Tenant, "send_email"));

        await AssertNotRunAsync(h, action, "tool_unavailable");
    }

    [Fact]
    public async Task AUserWhoLostThePermission_FailsTheActionWithAClearError()
    {
        var h = new BackgroundHarness();
        h.AddTool("send_email", permissions: ["mail.send"]);
        h.UserPermissions.Add("mail.send");
        var action = await h.RequestApprovedAsync();
        h.UserPermissions.Remove("mail.send");

        await AssertNotRunAsync(h, action, ToolErrorCodes.Denied, "requires role");
    }

    [Fact]
    public async Task ADeactivatedUser_FailsTheAction()
    {
        var h = new BackgroundHarness();
        h.AddTool("send_email", permissions: ["mail.send"]);
        h.UserPermissions.Add("mail.send");
        var action = await h.RequestApprovedAsync();
        h.UserActive = false;

        await AssertNotRunAsync(h, action, ToolErrorCodes.Denied, "inactive");
    }

    [Fact]
    public async Task AnInactiveTenant_FailsTheAction()
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync();
        h.TenantStatus = TenantStatus.Suspended;

        await AssertNotRunAsync(h, action, "tenant_inactive");
    }

    [Fact]
    public async Task ATenantWithNoCatalogRecord_IsNotTreatedAsInactive()
    {
        var h = Harness();
        h.Tenants.Setup(t => t.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(ValueTask.FromResult<Tenant?>(null));
        var action = await h.RequestApprovedAsync();

        await h.Executor.ProcessAvailableAsync(Ct);

        Assert.Equal(BackgroundActionStatus.Succeeded, (await h.ReloadAsync(action)).Status);
    }

    [Theory]
    [InlineData(TenantStatus.Suspended)]
    [InlineData(TenantStatus.Deleted)]
    public async Task ASuspendedOrDeletedTenant_FailsTheAction(TenantStatus status)
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync();
        h.TenantStatus = status;

        await AssertNotRunAsync(h, action, "tenant_inactive");
    }

    [Fact]
    public async Task ADisabledAgent_FailsTheAction()
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync();
        h.Agents.Register(h.Agent with { IsEnabled = false });

        await AssertNotRunAsync(h, action, "agent_unavailable");
    }

    [Fact]
    public async Task AToolWhoseRiskRoseAfterTheApproval_IsNotRun()
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync();
        h.AddTool("send_email", ToolRisk.Privileged);

        await AssertNotRunAsync(h, action, "risk_changed", "risk");
    }

    [Fact]
    public async Task AToolThatNowNeedsApprovalWhileTheActionWasQueuedWithout_IsNotRun()
    {
        var h = Harness();
        var (action, _) = await h.RequestAsync("lookup", """{"to":"x"}""");
        h.AddTool("lookup", ToolRisk.ReadOnly, requiresApproval: true);

        await AssertNotRunAsync(h, action, "approval_now_required");
    }

    [Fact]
    public async Task AnExceededBudget_FailsTheAction()
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync();
        h.BudgetExceeded = true;

        await AssertNotRunAsync(h, action, "budget_exceeded");
    }

    [Fact]
    public async Task ArgumentsThatNoLongerMatchTheSchema_AreRefusedByThePipeline()
    {
        var h = Harness();
        var strict = new ToolDescriptor("strict", "d", [new ToolParameterDescriptor("n", null, "Int32", true)])
        {
            Risk = ToolRisk.Write,
            RequiresApproval = true,
            ExecutionMode = ToolExecutionMode.Background
        };
        h.Registry.Tools["strict"] = strict;
        var (action, _) = await h.RequestAsync("strict", """{"n":1}""");
        await h.Service.ApproveAsync(BackgroundHarness.Tenant, action.Id, "a", Ct);
        h.Registry.Tools["strict"] = strict with { Parameters = [new ToolParameterDescriptor("n", null, "Int32", true), new ToolParameterDescriptor("m", null, "Int32", true)] };

        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Failed, done.Status);
        Assert.Equal(ToolErrorCodes.InvalidArguments, done.ErrorCode);
        Assert.Equal(0, h.Invoker.CountFor("strict"));
    }

    // --- failures, timeouts, retries ---

    [Fact]
    public async Task AFailingTool_EndsTheActionFailed_WithoutRetryingASideEffectingCall()
    {
        var h = Harness();
        h.Invoker.Handlers["send_email"] = (_, _) => throw new InvalidOperationException("smtp down");
        var action = await h.RequestApprovedAsync();

        await h.Executor.ProcessAvailableAsync(Ct);
        h.Clock.Advance(TimeSpan.FromHours(1));
        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Failed, done.Status);
        Assert.Contains("smtp down", done.Error);
        Assert.Equal(1, done.Attempts);
        Assert.Equal(1, h.Invoker.CountFor("send_email"));
    }

    [Fact]
    public async Task ARetryableErrorOfANonIdempotentTool_IsNotRetried()
    {
        var h = Harness();
        h.Invoker.Handlers["send_email"] = (ctx, _) => Task.FromResult(
            new ToolInvocationResult(ctx.ToolUseId, "try later", IsError: true) { IsRetryable = true, ErrorCode = "busy" });
        var action = await h.RequestApprovedAsync();

        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Failed, done.Status);
        Assert.Equal("busy", done.ErrorCode);
        Assert.Equal(1, h.Invoker.CountFor("send_email"));
    }

    [Fact]
    public async Task ARetryableErrorOfAnIdempotentTool_IsRetriedWithBackoffAndAFreshToolUseId_UpToTheLimit()
    {
        var h = new BackgroundHarness(o => o.MaxAttempts = 3);
        h.AddTool("sync", ToolRisk.Write, requiresApproval: false, idempotent: true);
        h.Invoker.Handlers["sync"] = (ctx, _) => Task.FromResult(
            new ToolInvocationResult(ctx.ToolUseId, "busy", IsError: true) { IsRetryable = true, ErrorCode = "busy" });
        var (action, _) = await h.RequestAsync("sync", """{"to":"x"}""", toolCallId: "call-1");

        await h.Executor.ProcessAvailableAsync(Ct);
        var afterFirst = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Approved, afterFirst.Status);
        Assert.Equal(1, afterFirst.Attempts);
        Assert.True(afterFirst.NextAttemptAt > h.Clock.GetUtcNow());

        // Not claimable before the backoff has passed.
        Assert.Equal(0, await h.Executor.ProcessAvailableAsync(Ct));

        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await h.Executor.ProcessAvailableAsync(Ct);
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Failed, done.Status);
        Assert.Equal(3, done.Attempts);
        Assert.Equal(["call-1", "call-1~2", "call-1~3"], h.Invoker.Calls.Select(c => c.ToolUseId).ToArray());
    }

    [Fact]
    public async Task AReadOnlyToolIsRetrySafeWithoutDeclaringIt()
    {
        var h = Harness();
        var attempts = 0;
        h.Invoker.Handlers["lookup"] = (ctx, _) => Task.FromResult(
            ++attempts < 2
                ? new ToolInvocationResult(ctx.ToolUseId, "busy", IsError: true) { IsRetryable = true }
                : new ToolInvocationResult(ctx.ToolUseId, "found"));
        var (action, _) = await h.RequestAsync("lookup", """{"to":"x"}""");

        await h.Executor.ProcessAvailableAsync(Ct);
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Succeeded, done.Status);
        Assert.Equal("found", done.Result);
        Assert.Equal(2, done.Attempts);
    }

    [Fact]
    public async Task ATimeout_FailsTheAction_AndIsNotRetriedEvenForAnIdempotentTool()
    {
        var h = new BackgroundHarness();
        h.AddTool("slow", ToolRisk.Write, requiresApproval: false, idempotent: true, timeout: TimeSpan.FromMilliseconds(150));
        h.Invoker.Handlers["slow"] = async (ctx, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return new ToolInvocationResult(ctx.ToolUseId, "late");
        };
        var (action, _) = await h.RequestAsync("slow", """{"to":"x"}""");

        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Failed, done.Status);
        Assert.Equal(ToolErrorCodes.Timeout, done.ErrorCode);
        Assert.Equal(1, h.Invoker.CountFor("slow"));
    }

    [Fact]
    public async Task TheExecutorsTimeoutAppliesWhenTheToolDeclaresNone_NotTheRuntimesPerCallLimit()
    {
        // RuntimeLimits.Default would cut a call at 60 seconds; a background action is bound by its own option instead.
        var h = new BackgroundHarness(o => o.ExecutionTimeout = TimeSpan.FromMilliseconds(150));
        h.AddTool("slow", ToolRisk.Write, requiresApproval: false);
        h.Invoker.Handlers["slow"] = async (ctx, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return new ToolInvocationResult(ctx.ToolUseId, "late");
        };
        var (action, _) = await h.RequestAsync("slow", """{"to":"x"}""");

        await h.Executor.ProcessAvailableAsync(Ct);

        Assert.Equal(ToolErrorCodes.Timeout, (await h.ReloadAsync(action)).ErrorCode);
    }

    [Fact]
    public async Task ARateLimitedCall_DidNotRun_SoItIsQueuedAgainEvenForASideEffectingTool()
    {
        var h = new BackgroundHarness();
        var limited = h.AddTool("limited", ToolRisk.Write, requiresApproval: false) with { MaxCallsPerMinute = 1 };
        h.Registry.Tools["limited"] = limited;
        var (first, _) = await h.RequestAsync("limited", """{"to":"1"}""");
        var (second, _) = await h.RequestAsync("limited", """{"to":"2"}""");

        await h.Executor.ProcessAvailableAsync(Ct);

        var states = new[] { await h.ReloadAsync(first), await h.ReloadAsync(second) };
        Assert.Contains(states, a => a.Status == BackgroundActionStatus.Succeeded);
        var waiting = Assert.Single(states, a => a.Status == BackgroundActionStatus.Approved);
        Assert.Equal(ToolErrorCodes.Limited, waiting.ErrorCode);
        Assert.Equal(1, h.Invoker.CountFor("limited"));
    }

    // --- crash recovery and at-most-once ---

    private static async Task<BackgroundAction> MakeRunningAsync(BackgroundHarness h, BackgroundAction approved, TimeSpan leaseAgo)
    {
        var running = approved.Claim("dead-node", TimeSpan.FromSeconds(30), h.Clock.GetUtcNow() - leaseAgo - TimeSpan.FromSeconds(30));
        return (await h.Store.TryUpdateAsync(running, approved.Version, Ct))!;
    }

    [Fact]
    public async Task AnActionStuckRunningPastItsLease_IsFailedAsInterrupted_AndTheToolIsNotRunAgain()
    {
        var h = Harness();
        var approved = await h.RequestApprovedAsync();
        await MakeRunningAsync(h, approved, TimeSpan.FromMinutes(5));

        await h.Executor.ProcessAvailableAsync(Ct);
        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(approved);
        Assert.Equal(BackgroundActionStatus.Failed, done.Status);
        Assert.Equal("interrupted", done.ErrorCode);
        Assert.Contains("interrupted", done.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, h.Invoker.CountFor("send_email"));
        Assert.Equal(1, done.Attempts);
        Assert.Contains(await h.EventsOfAsync(approved.RunId), e => e.Type == AgentRunEventType.BackgroundActionFailed);
    }

    [Fact]
    public async Task ARunningActionWithALiveLease_IsLeftAlone()
    {
        var h = Harness();
        var approved = await h.RequestApprovedAsync();
        var running = approved.Claim("live-node", TimeSpan.FromMinutes(5), h.Clock.GetUtcNow());
        await h.Store.TryUpdateAsync(running, approved.Version, Ct);

        await h.Executor.SweepAsync(Ct);

        Assert.Equal(BackgroundActionStatus.Running, (await h.ReloadAsync(approved)).Status);
    }

    [Fact]
    public async Task AnInterruptedRetrySafeAction_GoesBackToTheQueueAndRunsAgain()
    {
        var h = Harness();
        var (approved, _) = await h.RequestAsync("lookup", """{"to":"x"}""");
        await MakeRunningAsync(h, approved, TimeSpan.FromMinutes(5));

        await h.Executor.SweepAsync(Ct);
        var requeued = await h.ReloadAsync(approved);
        Assert.Equal(BackgroundActionStatus.Approved, requeued.Status);
        Assert.Equal("interrupted", requeued.ErrorCode);

        h.Clock.Advance(TimeSpan.FromMinutes(5));
        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(approved);
        Assert.Equal(BackgroundActionStatus.Succeeded, done.Status);
        Assert.Equal(2, done.Attempts);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingARunningAction_StopsTheTool_AndEndsItCancelled(bool retrySafe)
    {
        var h = new BackgroundHarness();
        h.AddTool("slow", retrySafe ? ToolRisk.ReadOnly : ToolRisk.Write, requiresApproval: false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Invoker.Handlers["slow"] = async (ctx, token) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(8), token);
            return new ToolInvocationResult(ctx.ToolUseId, "not stopped");
        };
        var (action, _) = await h.RequestAsync("slow", """{"to":"x"}""");
        var running = h.Executor.ProcessAvailableAsync(Ct);
        await started.Task;

        var cancel = await h.Service.CancelAsync(BackgroundHarness.Tenant, action.Id, "admin", "changed my mind", Ct);
        await running;

        Assert.Equal(BackgroundActionDecisionOutcome.Ok, cancel.Outcome);
        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Cancelled, done.Status);
        Assert.Equal("admin", done.DecidedBy);
        Assert.Equal("changed my mind", done.DecisionReason);
        Assert.Null(done.ProtectedArguments);
        Assert.Equal(1, h.Invoker.CountFor("slow"));
        Assert.Contains(await h.EventsOfAsync(action.RunId), e => e.Type == AgentRunEventType.BackgroundActionCancelled);
    }

    [Fact]
    public async Task AToolThatFinishesDespiteACancellation_KeepsItsRealOutcome()
    {
        var h = new BackgroundHarness();
        h.AddTool("stubborn", ToolRisk.Write, requiresApproval: false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Invoker.Handlers["stubborn"] = async (ctx, _) =>
        {
            started.TrySetResult();
            await release.Task;
            return new ToolInvocationResult(ctx.ToolUseId, "sent anyway");
        };
        var (action, _) = await h.RequestAsync("stubborn", """{"to":"x"}""");
        var running = h.Executor.ProcessAvailableAsync(Ct);
        await started.Task;

        await h.Service.CancelAsync(BackgroundHarness.Tenant, action.Id, "admin", null, Ct);
        release.SetResult();
        await running;

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Succeeded, done.Status);
        Assert.Equal("sent anyway", done.Result);
    }

    [Fact]
    public async Task ASlowToolKeepsItsLeaseByRenewingIt_SoNobodyTreatsItAsInterrupted()
    {
        var h = new BackgroundHarness(o => o.LeaseDuration = TimeSpan.FromMilliseconds(300));
        h.AddTool("slow", ToolRisk.Write, requiresApproval: false);
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        h.Invoker.Handlers["slow"] = async (ctx, _) =>
        {
            started.TrySetResult();
            await release.Task;
            return new ToolInvocationResult(ctx.ToolUseId, "slept");
        };
        var (action, _) = await h.RequestAsync("slow", """{"to":"x"}""");
        var running = h.Executor.ProcessAvailableAsync(Ct);
        await started.Task;

        // Several lease lengths pass in the manual clock while the tool is still running; a sweep must see a renewed lease.
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(250, Ct);
            h.Clock.Advance(TimeSpan.FromMilliseconds(250));
            await h.NewExecutor().SweepAsync(Ct);
        }

        Assert.Equal(BackgroundActionStatus.Running, (await h.ReloadAsync(action)).Status);
        release.SetResult();
        await running;
        Assert.Equal(BackgroundActionStatus.Succeeded, (await h.ReloadAsync(action)).Status);
        Assert.Equal(1, h.Invoker.CountFor("slow"));
    }

    private sealed class FlakyRenewalStore(IBackgroundActionStore inner) : IBackgroundActionStore
    {
        private int _runningWrites;

        public int Failures { get; private set; }

        public ValueTask<(BackgroundAction Action, bool Created)> CreateIfAbsentAsync(BackgroundAction action, CancellationToken cancellationToken = default)
            => inner.CreateIfAbsentAsync(action, cancellationToken);

        public ValueTask<BackgroundAction?> GetAsync(string tenantId, string actionId, CancellationToken cancellationToken = default)
            => inner.GetAsync(tenantId, actionId, cancellationToken);

        public ValueTask<IReadOnlyList<BackgroundAction>> ListAsync(BackgroundActionQuery query, CancellationToken cancellationToken = default)
            => inner.ListAsync(query, cancellationToken);

        public ValueTask<int> CountByStatusAsync(string tenantId, IReadOnlyList<BackgroundActionStatus> statuses, CancellationToken cancellationToken = default)
            => inner.CountByStatusAsync(tenantId, statuses, cancellationToken);

        // The first write of a Running status is the claim; the next two are lease renewals, which fail as a store hiccup would.
        public ValueTask<BackgroundAction?> TryUpdateAsync(BackgroundAction next, long expectedVersion, CancellationToken cancellationToken = default)
        {
            if (next.Status == BackgroundActionStatus.Running && Interlocked.Increment(ref _runningWrites) is 2 or 3)
            {
                Failures++;
                throw new InvalidOperationException("The store is briefly unavailable.");
            }

            return inner.TryUpdateAsync(next, expectedVersion, cancellationToken);
        }

        public ValueTask<IReadOnlyList<BackgroundAction>> ListClaimableAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
            => inner.ListClaimableAsync(now, limit, cancellationToken);

        public ValueTask<IReadOnlyList<BackgroundAction>> ListStaleRunningAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
            => inner.ListStaleRunningAsync(now, limit, cancellationToken);

        public ValueTask<IReadOnlyList<BackgroundAction>> ListExpiredPendingAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
            => inner.ListExpiredPendingAsync(now, limit, cancellationToken);

        public ValueTask<int> DeleteRetentionExpiredAsync(DateTimeOffset now, int limit, CancellationToken cancellationToken = default)
            => inner.DeleteRetentionExpiredAsync(now, limit, cancellationToken);
    }

    [Fact]
    public async Task ATransientStoreErrorWhileRenewingTheLease_DoesNotLoseASuccessfulOutcome()
    {
        var h = new BackgroundHarness(o => o.LeaseDuration = TimeSpan.FromMilliseconds(300));
        h.AddTool("slow", ToolRisk.Write, requiresApproval: false);
        var flaky = new FlakyRenewalStore(h.Store);
        var executor = h.NewExecutor(flaky);
        h.Invoker.Handlers["slow"] = async (ctx, _) =>
        {
            await Task.Delay(600, Ct);
            return new ToolInvocationResult(ctx.ToolUseId, "finished");
        };
        var (action, _) = await h.RequestAsync("slow", """{"to":"x"}""");

        await executor.ProcessAvailableAsync(Ct);

        Assert.True(flaky.Failures >= 1);
        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Succeeded, done.Status);
        Assert.Equal("finished", done.Result);
        Assert.Equal(1, h.Invoker.CountFor("slow"));
    }

    [Fact]
    public async Task AnExecutorThatLostItsLease_DoesNotOverwriteTheOutcome()
    {
        var h = new BackgroundHarness(o => o.LeaseDuration = TimeSpan.FromMilliseconds(300));
        h.AddTool("slow", ToolRisk.Write, requiresApproval: false);
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        h.Invoker.Handlers["slow"] = async (ctx, _) =>
        {
            started.TrySetResult();
            await release.Task;
            return new ToolInvocationResult(ctx.ToolUseId, "late result");
        };
        var (action, _) = await h.RequestAsync("slow", """{"to":"x"}""");
        var running = h.Executor.ProcessAvailableAsync(Ct);
        await started.Task;

        // Another process settles the action (as the recovery sweep would) while the first one is still inside the tool.
        // The renewal also writes the action, so the takeover retries until its compare-and-set lands.
        BackgroundAction? taken = null;
        while (taken is null)
        {
            var current = await h.ReloadAsync(action);
            var settled = current.Fail("Interrupted: taken over.", "interrupted", h.Clock.GetUtcNow(), TimeSpan.FromDays(1));
            taken = await h.Store.TryUpdateAsync(settled, current.Version, Ct);
        }

        await Task.Delay(500, Ct);
        release.SetResult();
        await running;

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Failed, done.Status);
        Assert.Null(done.Result);
        Assert.Equal("interrupted", done.ErrorCode);
    }

    [Fact]
    public async Task AHostShutdownInTheMiddleOfACall_EndsANonRetrySafeActionAsInterrupted()
    {
        var h = Harness();
        var started = new TaskCompletionSource();
        h.Invoker.Handlers["send_email"] = async (ctx, token) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return new ToolInvocationResult(ctx.ToolUseId, "never");
        };
        var action = await h.RequestApprovedAsync();
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = h.Executor.ProcessAvailableAsync(stopping.Token);
        await started.Task;

        await stopping.CancelAsync();
        await running;

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Failed, done.Status);
        Assert.Equal("interrupted", done.ErrorCode);
        Assert.Equal(1, h.Invoker.CountFor("send_email"));
    }

    // --- expiry, retention, cancellation ---

    [Fact]
    public async Task APendingActionPastItsExpiry_ExpiresWithoutRunning_AndIsAuditedAndPublished()
    {
        var h = Harness();
        var (pending, _) = await h.RequestAsync();
        h.Clock.Advance(h.Options.PendingExpiry + TimeSpan.FromMinutes(1));

        await h.Executor.SweepAsync(Ct);

        var expired = await h.ReloadAsync(pending);
        Assert.Equal(BackgroundActionStatus.Expired, expired.Status);
        Assert.Equal(0, h.Invoker.CountFor("send_email"));
        Assert.Contains(await h.EventsOfAsync(pending.RunId), e => e.Type == AgentRunEventType.BackgroundActionExpired);
        Assert.Contains(await h.Audit.ListAsync(BackgroundHarness.Tenant, null, 50, Ct), e => e.Action == SecurityAuditAction.BackgroundActionExpired && e.Identifier == pending.Id);
        Assert.Equal(BackgroundActionStatus.Expired, (await h.Service.GetAsync(BackgroundHarness.Tenant, pending.Id, Ct))!.Status);
    }

    [Fact]
    public async Task AFinishedAction_IsDeletedAfterItsRetention()
    {
        var h = Harness(o => o.ResultRetention = TimeSpan.FromDays(2));
        var action = await h.RequestApprovedAsync();
        await h.Executor.ProcessAvailableAsync(Ct);
        Assert.NotNull(await h.ReloadAsync(action));

        h.Clock.Advance(TimeSpan.FromDays(1));
        await h.Executor.SweepAsync(Ct);
        Assert.NotNull(await h.Store.GetAsync(BackgroundHarness.Tenant, action.Id, Ct));

        h.Clock.Advance(TimeSpan.FromDays(2));
        await h.Executor.SweepAsync(Ct);
        Assert.Null(await h.Store.GetAsync(BackgroundHarness.Tenant, action.Id, Ct));
    }

    [Fact]
    public async Task ACancelledAction_IsNeverRun()
    {
        var h = Harness();
        var action = await h.RequestApprovedAsync();
        var cancelled = await h.Service.CancelAsync(BackgroundHarness.Tenant, action.Id, "admin", "changed my mind", Ct);
        Assert.True(cancelled.IsOk);

        await h.Executor.ProcessAvailableAsync(Ct);

        Assert.Equal(BackgroundActionStatus.Cancelled, (await h.ReloadAsync(action)).Status);
        Assert.Equal(0, h.Invoker.CountFor("send_email"));
    }

    // --- results, redaction, trail ---

    [Fact]
    public async Task AResult_IsRedactedAndCappedBeforeItIsStored()
    {
        var h = Harness(o => o.MaxResultCharacters = 256);
        h.Invoker.Handlers["send_email"] = (ctx, _) => Task.FromResult(new ToolInvocationResult(
            ctx.ToolUseId, """{"token":"abc123secret","note":"ok"} Authorization: Bearer abcdefghijklmnop """ + new string('x', 500)));
        var action = await h.RequestApprovedAsync();

        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Succeeded, done.Status);
        Assert.DoesNotContain("abc123secret", done.Result);
        Assert.DoesNotContain("abcdefghijklmnop", done.Result);
        Assert.True(done.ResultTruncated);
        Assert.True(done.Result!.Length <= 260);
    }

    [Fact]
    public async Task AnErrorMessage_IsRedacted()
    {
        var h = Harness();
        h.Invoker.Handlers["send_email"] = (_, _) => throw new InvalidOperationException("auth failed password=hunter2xyz for host");
        var action = await h.RequestApprovedAsync();

        await h.Executor.ProcessAvailableAsync(Ct);

        var done = await h.ReloadAsync(action);
        Assert.Equal(BackgroundActionStatus.Failed, done.Status);
        Assert.DoesNotContain("hunter2xyz", done.Error);
    }

    [Fact]
    public async Task TheLifecycleIsPublishedOnTheRunsStreamAndAudited_InOrder()
    {
        var h = Harness();
        var (pending, _) = await h.RequestAsync();
        await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "approver-1", Ct);
        await h.Executor.ProcessAvailableAsync(Ct);

        var events = (await h.EventsOfAsync(pending.RunId)).Where(e => e.Type >= AgentRunEventType.BackgroundActionRequested).ToList();
        Assert.Equal(
            [AgentRunEventType.BackgroundActionApproved, AgentRunEventType.BackgroundActionStarted, AgentRunEventType.BackgroundActionSucceeded],
            events.Select(e => e.Type).ToArray());
        Assert.Equal(events.Select(e => e.Sequence).OrderBy(s => s), events.Select(e => e.Sequence));
        Assert.Equal(events.Count, events.Select(e => e.Sequence).Distinct().Count());
        Assert.All(events, e => Assert.Equal(BackgroundHarness.Tenant, e.TenantId));

        var audit = await h.Audit.ListAsync(BackgroundHarness.Tenant, null, 50, Ct);
        Assert.Contains(audit, e => e.Action == SecurityAuditAction.BackgroundActionRequested && e.UserId == BackgroundHarness.User);
        Assert.Contains(audit, e => e.Action == SecurityAuditAction.BackgroundActionApproved && e.UserId == "approver-1");
        Assert.Contains(audit, e => e.Action == SecurityAuditAction.BackgroundActionSucceeded);
        // Background decisions must not show up as inline approvals.
        Assert.DoesNotContain(audit, e => e.Action is SecurityAuditAction.ToolApprovalGranted or SecurityAuditAction.ToolApprovalRejected);
    }

    [Fact]
    public async Task EventsPublishedAfterTheRunEnded_ContinueAfterTheRunsLastSequence()
    {
        var h = Harness();
        var runId = Guid.NewGuid();
        var run = new AgentRunId(runId);
        for (var i = 1; i <= 5; i++)
        {
            await h.Bus.PublishAsync(new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, "x", h.Clock.GetUtcNow()) { RunId = run, Sequence = i, TenantId = BackgroundHarness.Tenant }, Ct);
        }

        var (pending, _) = await h.RequestAsync(runId: runId);
        await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "a", Ct);

        var approved = await h.Bus.GetLastSequenceAsync(run, Ct);
        Assert.Equal(6, approved);
    }
}
