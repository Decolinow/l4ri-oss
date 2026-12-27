using System.Text.Json;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.BackgroundActions;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

public class BackgroundActionServiceTests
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
    public async Task ARequestedAction_IsPending_WithAnOpaqueIdAnExpiryAndARedactedSummary()
    {
        var h = Harness();

        var (action, created) = await h.RequestAsync(arguments: """{"to":"a@b.c","password":"hunter2","body":"hi"}""");

        Assert.True(created);
        Assert.Equal(BackgroundActionStatus.PendingApproval, action.Status);
        Assert.True(BackgroundActionId.IsWellFormed(action.Id));
        Assert.StartsWith("bga_", action.Id);
        Assert.Equal(h.Clock.GetUtcNow(), action.RequestedAt);
        Assert.Equal(h.Clock.GetUtcNow() + TimeSpan.FromDays(7), action.ExpiresAt);
        Assert.Equal("to=a@b.c, password=***, body=hi", action.ArgumentsSummary);
        Assert.DoesNotContain("hunter2", action.ArgumentsSummary);
        Assert.Equal(ToolRisk.Write, action.Risk);
        Assert.True(action.RequiresApproval);
        Assert.Null(action.DecidedBy);
    }

    [Fact]
    public async Task TheFullArguments_AreStoredEncrypted_AndTheSummaryIsCapped()
    {
        var h = Harness();
        var longValue = new string('v', 5000);
        var json = JsonSerializer.Serialize(new { to = "a@b.c", body = longValue });

        var (action, _) = await h.RequestAsync(arguments: json);

        Assert.NotNull(action.ProtectedArguments);
        Assert.NotEqual(json, action.ProtectedArguments);
        Assert.DoesNotContain("a@b.c", action.ProtectedArguments);
        Assert.Equal("iv-1", action.ArgumentsIv);
        Assert.Equal(json, BackgroundActionService.Unprotect(action, h.Encryption));
        Assert.True(action.ArgumentsSummary.Length <= SensitiveText.DefaultMaxSummaryLength + 1);
    }

    [Fact]
    public async Task WithoutAnEncryptionService_TheArgumentsAreKeptAsTextWithNoIv()
    {
        var h = new BackgroundHarness(encrypt: false);
        h.AddTool("send_email");

        var (action, _) = await h.RequestAsync();

        Assert.Null(action.ArgumentsIv);
        Assert.Equal("""{"to":"a@b.c"}""", BackgroundActionService.Unprotect(action, null));
    }

    [Fact]
    public async Task AToolCallIdThatIsRecordedTwice_YieldsOneAction()
    {
        var h = Harness();
        var runId = Guid.NewGuid();

        var (first, firstCreated) = await h.RequestAsync(runId: runId, toolCallId: "call-1");
        var (second, secondCreated) = await h.RequestAsync(runId: runId, toolCallId: "call-1");
        var (otherCall, otherCreated) = await h.RequestAsync(runId: runId, toolCallId: "call-2");
        var (otherRun, otherRunCreated) = await h.RequestAsync(toolCallId: "call-1");

        Assert.True(firstCreated);
        Assert.False(secondCreated);
        Assert.Equal(first.Id, second.Id);
        Assert.True(otherCreated);
        Assert.NotEqual(first.Id, otherCall.Id);
        Assert.True(otherRunCreated);
        Assert.NotEqual(first.Id, otherRun.Id);
    }

    [Fact]
    public async Task TheSameToolCallIdInTwoTenants_YieldsTwoActions()
    {
        var h = Harness();
        var runId = Guid.NewGuid();

        var (a, _) = await h.RequestAsync(runId: runId, toolCallId: "call-1", tenant: "tenant-a");
        var (b, created) = await h.RequestAsync(runId: runId, toolCallId: "call-1", tenant: "tenant-b");

        Assert.True(created);
        Assert.NotEqual(a.Id, b.Id);
    }

    [Fact]
    public async Task TooManyPendingActionsOfOneUser_AreRefusedWithAMessageForTheModel()
    {
        var h = Harness(o => o.MaxPendingPerUser = 2);
        await h.RequestAsync();
        await h.RequestAsync();

        var refused = await Assert.ThrowsAsync<BackgroundActionRefusedException>(() => h.RequestAsync());
        Assert.Contains("waiting for approval", refused.Message);

        // Another user is unaffected, and an action that needs no approval never counts.
        Assert.True((await h.RequestAsync(user: "user-2")).Created);
        Assert.True((await h.RequestAsync("lookup", """{"to":"x"}""")).Created);
    }

    [Fact]
    public async Task ModelReply_NamesTheActionIdAndStatus_AndSaysTheResultIsNotReturned()
    {
        var h = Harness();
        var (pending, _) = await h.RequestAsync();
        var (queued, _) = await h.RequestAsync("lookup", """{"to":"x"}""");

        using var pendingReply = JsonDocument.Parse(h.Service.BuildModelReply(pending));
        using var queuedReply = JsonDocument.Parse(h.Service.BuildModelReply(queued));

        Assert.Equal(pending.Id, pendingReply.RootElement.GetProperty("actionId").GetString());
        Assert.Equal("PendingApproval", pendingReply.RootElement.GetProperty("status").GetString());
        Assert.Contains("get_background_action", pendingReply.RootElement.GetProperty("message").GetString());
        Assert.Contains("approve", pendingReply.RootElement.GetProperty("message").GetString());
        Assert.Equal("Approved", queuedReply.RootElement.GetProperty("status").GetString());
    }

    // --- decisions ---

    [Fact]
    public async Task Approve_MovesAPendingActionToApproved_RecordsTheDecider_AndDoesNotRunTheTool()
    {
        var h = Harness();
        var (pending, _) = await h.RequestAsync();

        var result = await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "approver-1", Ct);

        Assert.True(result.IsOk);
        Assert.Equal(BackgroundActionStatus.Approved, result.Action!.Status);
        Assert.Equal("approver-1", result.Action.DecidedBy);
        Assert.Equal(h.Clock.GetUtcNow(), result.Action.DecidedAt);
        Assert.Equal(0, h.Invoker.CountFor("send_email"));
    }

    [Fact]
    public async Task Approve_WithALimitedToken_LimitsTheActionToIt()
    {
        var h = Harness();
        var pending = (await h.RequestAsync()).Action;

        var result = await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "approver-1", ["marketing.read"], Ct);

        Assert.Equal(["marketing.read"], result.Action!.PermissionCeiling);
        Assert.Equal(["marketing.read"], (await h.ReloadAsync(result.Action!)).PermissionCeiling);
    }

    [Fact]
    public async Task Approve_Twice_ConflictsTheSecondTime()
    {
        var h = Harness();
        var (pending, _) = await h.RequestAsync();
        await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "a", Ct);

        var second = await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "b", Ct);

        Assert.Equal(BackgroundActionDecisionOutcome.Conflict, second.Outcome);
        Assert.Equal("a", (await h.ReloadAsync(pending)).DecidedBy);
    }

    [Fact]
    public async Task Approve_RacingApprovals_HaveExactlyOneWinner()
    {
        var h = Harness();
        var (pending, _) = await h.RequestAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
            h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, $"user-{i}", Ct)));

        Assert.Single(results, r => r.IsOk);
        Assert.Equal(9, results.Count(r => r.Outcome == BackgroundActionDecisionOutcome.Conflict));
    }

    [Fact]
    public async Task APrivilegedAction_CannotBeApprovedByTheUserWhoRequestedIt_ButCanByAnotherUser()
    {
        var h = new BackgroundHarness();
        h.AddTool("wipe", ToolRisk.Privileged);
        var (pending, _) = await h.RequestAsync("wipe", """{"to":"x"}""", user: "owner");

        var own = await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "owner", Ct);
        var ownDifferentCase = await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "OWNER", Ct);

        Assert.Equal(BackgroundActionDecisionOutcome.Conflict, own.Outcome);
        Assert.Equal(BackgroundActionService.RequesterMayNotApprovePrivileged, own.Message);
        Assert.Equal(BackgroundActionDecisionOutcome.Conflict, ownDifferentCase.Outcome);
        Assert.Equal(BackgroundActionStatus.PendingApproval, (await h.ReloadAsync(pending)).Status);

        var other = await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "admin", Ct);
        Assert.True(other.IsOk);
    }

    [Fact]
    public async Task WhenTheTenantRequiresASecondPerson_NoActionIsApprovedByItsRequester()
    {
        var h = new BackgroundHarness();
        h.AddTool("send", ToolRisk.Destructive);
        var (pending, _) = await h.RequestAsync("send", """{"to":"x"}""", user: "owner");
        var service = new BackgroundActionService(
            h.Store, h.Notifier, h.Options, clock: h.Clock,
            approvals: new ToolApprovalOptions { SecondPersonTenants = [BackgroundHarness.Tenant] });

        var own = await service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "owner", Ct);
        var other = await service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "admin", Ct);

        Assert.Equal(BackgroundActionDecisionOutcome.Conflict, own.Outcome);
        Assert.Equal(ToolApprovalOptions.SecondPersonRequired, own.Message);
        Assert.True(other.IsOk);
    }

    [Fact]
    public async Task ANonPrivilegedAction_MayBeApprovedByItsRequester_AndDenyingNeverNeedsAnotherUser()
    {
        var h = Harness();
        var (first, _) = await h.RequestAsync(user: "owner");
        var (second, _) = await h.RequestAsync(user: "owner");

        Assert.True((await h.Service.ApproveAsync(BackgroundHarness.Tenant, first.Id, "owner", Ct)).IsOk);
        Assert.True((await h.Service.RejectAsync(BackgroundHarness.Tenant, second.Id, "owner", "changed my mind", Ct)).IsOk);
    }

    [Fact]
    public async Task Reject_NeedsAReason_RecordsIt_AndNeverRunsTheTool()
    {
        var h = Harness();
        var (pending, _) = await h.RequestAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => h.Service.RejectAsync(BackgroundHarness.Tenant, pending.Id, "a", "  ", Ct));
        var result = await h.Service.RejectAsync(BackgroundHarness.Tenant, pending.Id, "reviewer", "not allowed", Ct);
        await h.Executor.ProcessAvailableAsync(Ct);

        Assert.True(result.IsOk);
        var stored = await h.ReloadAsync(pending);
        Assert.Equal(BackgroundActionStatus.Rejected, stored.Status);
        Assert.Equal("not allowed", stored.DecisionReason);
        Assert.Equal("reviewer", stored.DecidedBy);
        Assert.Null(stored.ProtectedArguments);
        Assert.Equal(0, h.Invoker.CountFor("send_email"));
        var audit = await h.Audit.ListAsync(BackgroundHarness.Tenant, null, 10, Ct);
        Assert.Contains(audit, e => e.Action == SecurityAuditAction.BackgroundActionRejected && e.Detail.Contains("not allowed"));
    }

    [Fact]
    public async Task Reject_OfAnApprovedAction_Conflicts()
    {
        var h = Harness();
        var approved = await h.RequestApprovedAsync();

        var result = await h.Service.RejectAsync(BackgroundHarness.Tenant, approved.Id, "x", "late", Ct);

        Assert.Equal(BackgroundActionDecisionOutcome.Conflict, result.Outcome);
        Assert.Equal(BackgroundActionStatus.Approved, (await h.ReloadAsync(approved)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_WorksOnPendingAndApprovedActions(bool approveFirst)
    {
        var h = Harness();
        var action = approveFirst ? await h.RequestApprovedAsync() : (await h.RequestAsync()).Action;

        var result = await h.Service.CancelAsync(BackgroundHarness.Tenant, action.Id, "admin", "no longer needed", Ct);

        Assert.True(result.IsOk);
        Assert.Equal(BackgroundActionStatus.Cancelled, result.Action!.Status);
        Assert.Equal("no longer needed", result.Action.DecisionReason);
        Assert.Contains(await h.EventsOfAsync(action.RunId), e => e.Type == AgentRunEventType.BackgroundActionCancelled);
    }

    [Fact]
    public async Task Cancel_OfAFinishedActionConflicts_AndOfARunningOneIsRecordedForTheExecutor()
    {
        var h = Harness();
        var approved = await h.RequestApprovedAsync();
        var running = approved.Claim("node", TimeSpan.FromMinutes(1), h.Clock.GetUtcNow());
        await h.Store.TryUpdateAsync(running, approved.Version, Ct);

        var whileRunning = await h.Service.CancelAsync(BackgroundHarness.Tenant, approved.Id, "admin", null, Ct);
        await h.Executor.SweepAsync(Ct);
        var done = await h.RequestApprovedAsync();
        await h.Executor.ProcessAvailableAsync(Ct);
        var afterRun = await h.Service.CancelAsync(BackgroundHarness.Tenant, done.Id, "admin", null, Ct);

        Assert.Equal(BackgroundActionDecisionOutcome.Ok, whileRunning.Outcome);
        Assert.Equal(BackgroundActionStatus.Running, whileRunning.Action!.Status);
        Assert.Equal(BackgroundActionDecisionOutcome.Conflict, afterRun.Outcome);
        Assert.Equal(BackgroundActionStatus.Succeeded, (await h.ReloadAsync(done)).Status);
    }

    [Fact]
    public async Task CancelRacingAClaim_LeavesExactlyOneOutcome_AndTheToolRunsOnlyIfTheClaimWon()
    {
        for (var round = 0; round < 25; round++)
        {
            var h = Harness();
            var approved = await h.RequestApprovedAsync();

            var cancel = h.Service.CancelAsync(BackgroundHarness.Tenant, approved.Id, "admin", null, Ct);
            var run = Task.Run(() => h.Executor.ProcessAsync(approved, Ct), Ct);
            var cancelled = await cancel;
            await run;
            var final = await h.ReloadAsync(approved);

            if (cancelled.IsOk)
            {
                Assert.Equal(BackgroundActionStatus.Cancelled, final.Status);
                Assert.Equal(0, h.Invoker.CountFor("send_email"));
            }
            else
            {
                Assert.Equal(BackgroundActionStatus.Succeeded, final.Status);
                Assert.Equal(1, h.Invoker.CountFor("send_email"));
            }
        }
    }

    [Fact]
    public async Task ADecisionOnAnActionPastItsPendingExpiry_ConflictsAndExpiresIt()
    {
        var h = Harness();
        var (pending, _) = await h.RequestAsync();
        h.Clock.Advance(TimeSpan.FromDays(8));

        var approve = await h.Service.ApproveAsync(BackgroundHarness.Tenant, pending.Id, "a", Ct);

        Assert.Equal(BackgroundActionDecisionOutcome.Conflict, approve.Outcome);
        Assert.Equal(BackgroundActionStatus.Expired, (await h.ReloadAsync(pending)).Status);
        Assert.Equal(BackgroundActionStatus.Expired, (await h.Service.ListAsync(new BackgroundActionQuery(BackgroundHarness.Tenant), Ct)).Single().Status);
    }

    [Fact]
    public async Task APendingActionPastItsExpiry_ReadsAsExpiredBeforeTheSweepRuns()
    {
        var h = Harness();
        var (pending, _) = await h.RequestAsync();
        h.Clock.Advance(TimeSpan.FromDays(8));

        var read = await h.Service.GetAsync(BackgroundHarness.Tenant, pending.Id, Ct);

        Assert.Equal(BackgroundActionStatus.Expired, read!.Status);
        Assert.Equal(BackgroundActionStatus.PendingApproval, (await h.ReloadAsync(pending)).Status);
    }

    [Fact]
    public async Task Decisions_OnAnotherTenantsActionOrAMalformedId_AreNotFound()
    {
        var h = Harness();
        var (pending, _) = await h.RequestAsync();

        Assert.Equal(BackgroundActionDecisionOutcome.NotFound, (await h.Service.ApproveAsync("other-tenant", pending.Id, "a", Ct)).Outcome);
        Assert.Equal(BackgroundActionDecisionOutcome.NotFound, (await h.Service.RejectAsync("other-tenant", pending.Id, "a", "r", Ct)).Outcome);
        Assert.Equal(BackgroundActionDecisionOutcome.NotFound, (await h.Service.CancelAsync("other-tenant", pending.Id, "a", null, Ct)).Outcome);
        Assert.Equal(BackgroundActionDecisionOutcome.NotFound, (await h.Service.ApproveAsync(BackgroundHarness.Tenant, "not-an-id", "a", Ct)).Outcome);
        Assert.Equal(BackgroundActionDecisionOutcome.NotFound, (await h.Service.ApproveAsync(BackgroundHarness.Tenant, BackgroundActionId.New(), "a", Ct)).Outcome);
        Assert.Equal(BackgroundActionStatus.PendingApproval, (await h.ReloadAsync(pending)).Status);
    }

    [Fact]
    public async Task ADecidedActionsArgumentsAreDropped_SoNothingSensitiveOutlivesIt()
    {
        var h = Harness();
        var approved = await h.RequestApprovedAsync();
        Assert.NotNull(approved.ProtectedArguments);

        await h.Executor.ProcessAvailableAsync(Ct);

        Assert.Null((await h.ReloadAsync(approved)).ProtectedArguments);
    }

    // --- options ---

    [Fact]
    public void Options_DefaultToSevenDaysOfPendingExpiryAndThirtyDaysOfRetention()
    {
        var options = BackgroundActionOptions.FromConfiguration(new ConfigurationBuilder().Build());

        Assert.Equal(TimeSpan.FromDays(7), options.PendingExpiry);
        Assert.Equal(TimeSpan.FromDays(30), options.ResultRetention);
        Assert.True(options.ExecutorEnabled);
        Assert.Equal(4, options.MaxConcurrency);
        Assert.Equal(TimeSpan.FromSeconds(2), options.PollInterval);
        Assert.Equal(1, new BackgroundActionOptions { MaxAttempts = 1 }.MaxAttempts);
    }

    [Fact]
    public void Options_ReadTheConfigurationSection()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Runtime:BackgroundActions:PendingExpiry"] = "1.00:00:00",
            ["Lari:Runtime:BackgroundActions:ResultRetention"] = "2.00:00:00",
            ["Lari:Runtime:BackgroundActions:PollInterval"] = "00:00:05",
            ["Lari:Runtime:BackgroundActions:MaxConcurrency"] = "8",
            ["Lari:Runtime:BackgroundActions:ExecutorEnabled"] = "false",
            ["Lari:Runtime:BackgroundActions:MaxAttempts"] = "5",
            ["Lari:Runtime:BackgroundActions:MaxPendingPerUser"] = "7"
        }).Build();

        var options = BackgroundActionOptions.FromConfiguration(configuration);

        Assert.Equal(TimeSpan.FromDays(1), options.PendingExpiry);
        Assert.Equal(TimeSpan.FromDays(2), options.ResultRetention);
        Assert.Equal(TimeSpan.FromSeconds(5), options.PollInterval);
        Assert.Equal(8, options.MaxConcurrency);
        Assert.False(options.ExecutorEnabled);
        Assert.Equal(5, options.MaxAttempts);
        Assert.Equal(7, options.MaxPendingPerUser);
    }

    [Theory]
    [InlineData("PendingExpiry", "00:00:01")]
    [InlineData("PendingExpiry", "9999.00:00:00")]
    [InlineData("ResultRetention", "00:01:00")]
    [InlineData("PollInterval", "00:00:00.010")]
    [InlineData("MaxConcurrency", "0")]
    [InlineData("MaxConcurrency", "1000")]
    [InlineData("MaxAttempts", "0")]
    [InlineData("LeaseDuration", "00:00:01")]
    [InlineData("MaxResultCharacters", "10")]
    [InlineData("MaxPendingPerUser", "0")]
    [InlineData("MaxPendingPerUser", "201")]
    [InlineData("PendingExpiry", "soon")]
    [InlineData("MaxConcurrency", "many")]
    [InlineData("ExecutorEnabled", "maybe")]
    public void Options_RejectAValueOutOfRangeOrUnparsable_AtStartup(string key, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Lari:Runtime:BackgroundActions:{key}"] = value
        }).Build();

        var error = Assert.Throws<InvalidOperationException>(() => BackgroundActionOptions.FromConfiguration(configuration));
        Assert.Contains(key, error.Message);
    }

    [Fact]
    public void Backoff_DoublesFromTheConfiguredBaseUpToTenMinutes()
    {
        var options = new BackgroundActionOptions { RetryBackoff = TimeSpan.FromSeconds(10) };

        Assert.Equal(TimeSpan.FromSeconds(10), options.BackoffFor(2));
        Assert.Equal(TimeSpan.FromSeconds(20), options.BackoffFor(3));
        Assert.Equal(TimeSpan.FromSeconds(40), options.BackoffFor(4));
        Assert.Equal(TimeSpan.FromMinutes(10), options.BackoffFor(30));
    }
}
