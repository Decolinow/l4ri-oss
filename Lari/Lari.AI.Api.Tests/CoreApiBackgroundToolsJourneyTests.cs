using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// Background (detached) tools through the real host and a fake chat client: the model calls a background tool and gets an action id back
/// while the run completes without waiting; the action appears in the approvals inbox; a decision made over HTTP (with no chat tab open)
/// lets the executor run the tool exactly once; and in a later turn the model reads the outcome with <c>get_background_action</c>.
/// </summary>
public sealed class CoreApiBackgroundToolsJourneyTests
{
    private const string Password = "Valid-password-42!";
    private const string SendTool = "bg_send_email";
    private const string PrivilegedTool = "bg_privileged";
    private const string PingTool = "bg_ping";
    private const string ToolOutput = "email-sent-42";
    private const string SendPermission = "background.send";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ApproveJourney_RunCompletesWithoutWaiting_ExecutorRunsTheToolOnce_AndASecondTurnReadsTheResult()
    {
        await using var world = await World.CreateAsync();

        // Turn 1: the model calls the background tool and the run is over at once.
        var run1 = await world.StartAsync(world.Owner, "mail ana@example.com");
        var finished = await world.WaitForTerminalAsync(run1);
        Assert.Equal(AgentRunState.Completed, finished.State);
        Assert.Equal(0, world.Tools.SendCalls);
        Assert.Equal(2, world.Chat.Requests.Count);
        var firstReply = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement;
        var actionId = firstReply.GetProperty("actionId").GetString()!;
        Assert.StartsWith("bga_", actionId);
        Assert.Equal("PendingApproval", firstReply.GetProperty("status").GetString());

        // It is not an inline approval: nothing waits in the run inbox.
        Assert.DoesNotContain(await world.InlinePendingAsync(world.Approver), i => i.GetProperty("runId").GetGuid() == run1);
        Assert.NotEqual(AgentRunState.WaitingForApproval, (await world.RunAsync(run1)).State);

        // The action is pending in the background inbox for the administrator and for the owner, and for nobody else.
        var item = Assert.Single(await world.PendingAsync(world.Approver), i => i.GetProperty("id").GetString() == actionId);
        Assert.Equal("background", item.GetProperty("kind").GetString());
        Assert.Equal("PendingApproval", item.GetProperty("status").GetString());
        Assert.Equal(SendTool, item.GetProperty("toolName").GetString());
        Assert.Equal("Write", item.GetProperty("risk").GetString());
        Assert.Equal("to=ana@example.com", item.GetProperty("argumentsSummary").GetString());
        Assert.Equal(run1, item.GetProperty("runId").GetGuid());
        Assert.Equal(world.AgentId, item.GetProperty("agentId").GetGuid());
        Assert.Equal(world.OwnerId, item.GetProperty("requestedBy").GetString());
        Assert.True(item.GetProperty("canApprove").GetBoolean());
        Assert.True(item.GetProperty("canCancel").GetBoolean());
        Assert.Contains(await world.PendingAsync(world.Owner), i => i.GetProperty("id").GetString() == actionId);
        Assert.DoesNotContain(await world.PendingAsync(world.Other), i => i.GetProperty("id").GetString() == actionId);

        // The administrator approves over HTTP. Nothing runs until the executor picks it up, and the run is not resumed.
        using var approve = await world.Approver.PostAsync($"/api/lari/approvals/background/{actionId}/approve", null, Ct);
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        var detail = await world.WaitForStatusAsync(world.Approver, actionId, "Succeeded");
        Assert.Equal(1, world.Tools.SendCalls);
        Assert.Equal(ToolOutput, detail.GetProperty("action").GetProperty("result").GetString());
        Assert.Equal(world.ApproverId, detail.GetProperty("action").GetProperty("decidedBy").GetString());
        Assert.Equal(1, detail.GetProperty("action").GetProperty("attempts").GetInt32());
        Assert.Equal(2, world.Chat.Requests.Count);
        var timeline = detail.GetProperty("timeline").EnumerateArray().Select(e => e.GetProperty("event").GetString()).ToArray();
        Assert.Equal(["requested", "approved", "started", "succeeded"], timeline);

        // A second decision is a conflict, never a second execution.
        using var again = await world.Approver.PostAsync($"/api/lari/approvals/background/{actionId}/approve", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        await Task.Delay(400, Ct);
        Assert.Equal(1, world.Tools.SendCalls);

        // Pending no more; listed in the history with its final status.
        Assert.DoesNotContain(await world.PendingAsync(world.Approver), i => i.GetProperty("id").GetString() == actionId);
        Assert.Contains(await world.HistoryAsync(world.Approver), i => i.GetProperty("id").GetString() == actionId && i.GetProperty("status").GetString() == "Succeeded");

        // Audit entries name who did what.
        var audit = await world.Audit.ListAsync("default", null, 200, Ct);
        Assert.Contains(audit, e => e.Action == SecurityAuditAction.BackgroundActionRequested && e.Identifier == actionId && e.UserId == world.OwnerId);
        Assert.Contains(audit, e => e.Action == SecurityAuditAction.BackgroundActionApproved && e.Identifier == actionId && e.UserId == world.ApproverId);
        Assert.Contains(audit, e => e.Action == SecurityAuditAction.BackgroundActionSucceeded && e.Identifier == actionId);
        Assert.DoesNotContain(audit, e => e.Action is SecurityAuditAction.ToolApprovalGranted or SecurityAuditAction.ToolApprovalRejected);

        // The run's stream carries the whole life of the action, the late events after the run's own end.
        var events = await world.EventsAsync(run1);
        var types = events.Select(e => e.Type).ToList();
        Assert.True(types.IndexOf(AgentRunEventType.BackgroundActionRequested) >= 0);
        Assert.True(types.IndexOf(AgentRunEventType.RunCompleted) > types.IndexOf(AgentRunEventType.BackgroundActionRequested));
        var approvedAt = types.IndexOf(AgentRunEventType.BackgroundActionApproved);
        var startedAt = types.IndexOf(AgentRunEventType.BackgroundActionStarted);
        var succeededAt = types.IndexOf(AgentRunEventType.BackgroundActionSucceeded);
        Assert.True(types.IndexOf(AgentRunEventType.RunCompleted) < approvedAt && approvedAt < startedAt && startedAt < succeededAt);
        Assert.Equal(events.Count, events.Select(e => e.Sequence).Distinct().Count());
        Assert.Equal(events.Select(e => e.Sequence).OrderBy(s => s), events.Select(e => e.Sequence));

        // Turn 2, a different run: the model asks about the action and receives status and result.
        var run2 = await world.StartAsync(world.Owner, $"status {actionId}");
        Assert.Equal(AgentRunState.Completed, (await world.WaitForTerminalAsync(run2)).State);
        var got = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement;
        Assert.Equal(actionId, got.GetProperty("actionId").GetString());
        Assert.Equal("Succeeded", got.GetProperty("status").GetString());
        Assert.Equal(ToolOutput, got.GetProperty("result").GetString());
        Assert.Equal(SendTool, got.GetProperty("toolName").GetString());

        // And the listing finds it.
        var run3 = await world.StartAsync(world.Owner, "list");
        Assert.Equal(AgentRunState.Completed, (await world.WaitForTerminalAsync(run3)).State);
        var list = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement;
        Assert.Contains(list.GetProperty("items").EnumerateArray(), i => i.GetProperty("actionId").GetString() == actionId);

        // The tool ran once through the whole story.
        Assert.Equal(1, world.Tools.SendCalls);
    }

    [Fact]
    public async Task DenyJourney_NeedsAReason_NeverRunsTheTool_AndTheModelSeesRejectedWithTheReason()
    {
        await using var world = await World.CreateAsync();
        var run1 = await world.StartAsync(world.Owner, "mail ana@example.com");
        await world.WaitForTerminalAsync(run1);
        var actionId = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement.GetProperty("actionId").GetString()!;

        using var noReason = await world.Approver.PostAsJsonAsync($"/api/lari/approvals/background/{actionId}/deny", new { }, Ct);
        using var blankReason = await world.Approver.PostAsJsonAsync($"/api/lari/approvals/background/{actionId}/deny", new { reason = "   " }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, blankReason.StatusCode);

        using var deny = await world.Approver.PostAsJsonAsync($"/api/lari/approvals/background/{actionId}/deny", new { reason = "wrong recipient" }, Ct);
        Assert.Equal(HttpStatusCode.OK, deny.StatusCode);
        await Task.Delay(500, Ct);
        Assert.Equal(0, world.Tools.SendCalls);

        var detail = await world.GetAsync(world.Approver, actionId);
        Assert.Equal("Rejected", detail.GetProperty("action").GetProperty("status").GetString());
        Assert.Equal("wrong recipient", detail.GetProperty("action").GetProperty("decisionReason").GetString());
        Assert.Equal(world.ApproverId, detail.GetProperty("action").GetProperty("decidedBy").GetString());

        // Denying again, approving or cancelling a denied action conflict.
        Assert.Equal(HttpStatusCode.Conflict, (await world.Approver.PostAsJsonAsync($"/api/lari/approvals/background/{actionId}/deny", new { reason = "again" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await world.Approver.PostAsync($"/api/lari/approvals/background/{actionId}/approve", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await world.Approver.PostAsJsonAsync($"/api/lari/approvals/background/{actionId}/cancel", new { }, Ct)).StatusCode);

        var run2 = await world.StartAsync(world.Owner, $"status {actionId}");
        await world.WaitForTerminalAsync(run2);
        var got = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement;
        Assert.Equal("Rejected", got.GetProperty("status").GetString());
        Assert.Equal("wrong recipient", got.GetProperty("reason").GetString());

        Assert.Contains(await world.Audit.ListAsync("default", null, 200, Ct),
            e => e.Action == SecurityAuditAction.BackgroundActionRejected && e.UserId == world.ApproverId && e.Detail.Contains("wrong recipient", StringComparison.Ordinal));
        Assert.Contains((await world.EventsAsync(run1)).Select(e => e.Type), t => t == AgentRunEventType.BackgroundActionRejected);
        Assert.Contains(await world.HistoryAsync(world.Approver), i => i.GetProperty("id").GetString() == actionId && i.GetProperty("status").GetString() == "Rejected");
    }

    [Fact]
    public async Task CancelJourney_WithdrawsAPendingAction_AndTheToolNeverRuns()
    {
        await using var world = await World.CreateAsync();
        var run1 = await world.StartAsync(world.Owner, "mail ana@example.com");
        await world.WaitForTerminalAsync(run1);
        var actionId = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement.GetProperty("actionId").GetString()!;

        // The owner may cancel their own request without the administrator.
        using var cancel = await world.Owner.PostAsJsonAsync($"/api/lari/approvals/background/{actionId}/cancel", new { reason = "typo" }, Ct);
        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
        await Task.Delay(500, Ct);

        var detail = await world.GetAsync(world.Owner, actionId);
        Assert.Equal("Cancelled", detail.GetProperty("action").GetProperty("status").GetString());
        Assert.Equal("typo", detail.GetProperty("action").GetProperty("decisionReason").GetString());
        Assert.Equal(0, world.Tools.SendCalls);
        Assert.Equal(HttpStatusCode.Conflict, (await world.Approver.PostAsync($"/api/lari/approvals/background/{actionId}/approve", null, Ct)).StatusCode);
        Assert.Contains((await world.EventsAsync(run1)).Select(e => e.Type), t => t == AgentRunEventType.BackgroundActionCancelled);
        Assert.Contains(await world.Audit.ListAsync("default", null, 200, Ct), e => e.Action == SecurityAuditAction.BackgroundActionCancelled && e.UserId == world.OwnerId);
    }

    [Fact]
    public async Task ExpiryJourney_APendingActionPastItsExpiry_ExpiresAndCanNoLongerBeDecided()
    {
        await using var world = await World.CreateAsync();
        var run1 = await world.StartAsync(world.Owner, "mail ana@example.com");
        await world.WaitForTerminalAsync(run1);
        var actionId = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement.GetProperty("actionId").GetString()!;

        // Move the expiry into the past, as if the configured time had gone by.
        var store = world.Services.GetRequiredService<IBackgroundActionStore>();
        var stored = (await store.GetAsync("default", actionId, Ct))!;
        Assert.NotNull(await store.TryUpdateAsync(stored with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) }, stored.Version, Ct));

        using var approve = await world.Approver.PostAsync($"/api/lari/approvals/background/{actionId}/approve", null, Ct);
        Assert.Equal(HttpStatusCode.Conflict, approve.StatusCode);
        var detail = await world.WaitForStatusAsync(world.Approver, actionId, "Expired");
        Assert.Equal("Expired", detail.GetProperty("action").GetProperty("status").GetString());
        Assert.Equal(0, world.Tools.SendCalls);
        Assert.Contains((await world.EventsAsync(run1)).Select(e => e.Type), t => t == AgentRunEventType.BackgroundActionExpired);

        var run2 = await world.StartAsync(world.Owner, $"status {actionId}");
        await world.WaitForTerminalAsync(run2);
        Assert.Equal("Expired", JsonDocument.Parse(world.Chat.LastToolResult()).RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task AToolThatNeedsNoApproval_RunsInTheBackgroundAtOnce_WithoutEverBeingPending()
    {
        await using var world = await World.CreateAsync();
        var run1 = await world.StartAsync(world.Owner, "ping example.com");
        await world.WaitForTerminalAsync(run1);
        var reply = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement;
        var actionId = reply.GetProperty("actionId").GetString()!;

        Assert.Equal("Approved", reply.GetProperty("status").GetString());
        Assert.DoesNotContain(await world.PendingAsync(world.Approver), i => i.GetProperty("id").GetString() == actionId);
        var detail = await world.WaitForStatusAsync(world.Approver, actionId, "Succeeded");
        Assert.Equal("example.com is up", detail.GetProperty("action").GetProperty("result").GetString());
        Assert.False(detail.GetProperty("action").GetProperty("requiresApproval").GetBoolean());
        Assert.Equal(1, world.Tools.PingCalls);
    }

    [Fact]
    public async Task Scope_AMemberSeesAndDecidesOnlyTheirOwnActions_AnotherTenantAndAnonymousSeeNothing()
    {
        await using var world = await World.CreateAsync();
        var run1 = await world.StartAsync(world.Owner, "mail ana@example.com");
        await world.WaitForTerminalAsync(run1);
        var actionId = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement.GetProperty("actionId").GetString()!;
        var path = $"/api/lari/approvals/background/{actionId}";

        // Another member: not found for every verb, absent from the lists.
        Assert.Equal(HttpStatusCode.NotFound, (await world.Other.GetAsync(path, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await world.Other.PostAsync(path + "/approve", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await world.Other.PostAsJsonAsync(path + "/deny", new { reason = "x" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await world.Other.PostAsJsonAsync(path + "/cancel", new { }, Ct)).StatusCode);
        Assert.Empty(await world.PendingAsync(world.Other));

        // Another tenant (even an administrator there) and an unknown or malformed id answer the same way.
        using var foreign = await world.OtherTenantClientAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await foreign.GetAsync(path, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await foreign.PostAsync(path + "/approve", null, Ct)).StatusCode);
        Assert.Empty(await world.PendingAsync(foreign));
        Assert.Equal(HttpStatusCode.NotFound, (await world.Approver.GetAsync("/api/lari/approvals/background/" + BackgroundActionId.New(), Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await world.Approver.GetAsync("/api/lari/approvals/background/not-an-id", Ct)).StatusCode);

        using var anonymous = world.CreateAnonymousClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/lari/approvals/background", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync(path + "/approve", null, Ct)).StatusCode);

        var stored = (await world.Services.GetRequiredService<IBackgroundActionStore>().GetAsync("default", actionId, Ct))!;
        Assert.Equal(BackgroundActionStatus.PendingApproval, stored.Status);
        Assert.Equal(0, world.Tools.SendCalls);

        // The owner may decide their own non-privileged action.
        Assert.Equal(HttpStatusCode.OK, (await world.Owner.PostAsync(path + "/approve", null, Ct)).StatusCode);
        await world.WaitForStatusAsync(world.Owner, actionId, "Succeeded");
        Assert.Equal(1, world.Tools.SendCalls);
    }

    [Fact]
    public async Task TheAgentQueryTools_NeverRevealAnotherUsersAction()
    {
        await using var world = await World.CreateAsync();
        var run1 = await world.StartAsync(world.Owner, "mail ana@example.com");
        await world.WaitForTerminalAsync(run1);
        var actionId = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement.GetProperty("actionId").GetString()!;

        // Another member of the same tenant runs the same agent and asks for the owner's id.
        var otherRun = await world.StartAsync(world.Other, $"status {actionId}");
        await world.WaitForTerminalAsync(otherRun);
        var other = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement;
        Assert.Equal("not_found", other.GetProperty("error").GetString());

        var unknownRun = await world.StartAsync(world.Other, $"status {BackgroundActionId.New()}");
        await world.WaitForTerminalAsync(unknownRun);
        Assert.Equal(other.GetRawText(), JsonDocument.Parse(world.Chat.LastToolResult()).RootElement.GetRawText());

        var listRun = await world.StartAsync(world.Other, "list");
        await world.WaitForTerminalAsync(listRun);
        Assert.Empty(JsonDocument.Parse(world.Chat.LastToolResult()).RootElement.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task APrivilegedBackgroundTool_NeedsThePrivilegedApprovalPermission_ForTheOwner()
    {
        await using var world = await World.CreateAsync();
        var run1 = await world.StartAsync(world.Owner, "priv");
        await world.WaitForTerminalAsync(run1);
        var actionId = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement.GetProperty("actionId").GetString()!;
        var item = (await world.PendingAsync(world.Owner)).Single(i => i.GetProperty("id").GetString() == actionId);
        Assert.True(item.GetProperty("requiresPrivilege").GetBoolean());
        Assert.False(item.GetProperty("canApprove").GetBoolean());

        Assert.Equal(HttpStatusCode.Forbidden, (await world.Owner.PostAsync($"/api/lari/approvals/background/{actionId}/approve", null, Ct)).StatusCode);
        Assert.Equal(0, world.Tools.PrivilegedCalls);
        // Denying never needs the permission.
        // An administrator may approve it.
        Assert.Equal(HttpStatusCode.OK, (await world.Approver.PostAsync($"/api/lari/approvals/background/{actionId}/approve", null, Ct)).StatusCode);
        await world.WaitForStatusAsync(world.Approver, actionId, "Succeeded");
        Assert.Equal(1, world.Tools.PrivilegedCalls);
    }

    [Fact]
    public async Task AnAdministrator_CannotApproveAPrivilegedActionTheyRequestedThemselves()
    {
        await using var world = await World.CreateAsync();
        var run = await world.StartAsync(world.Approver, "priv");
        await world.WaitForTerminalAsync(run);
        var actionId = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement.GetProperty("actionId").GetString()!;
        var item = (await world.PendingAsync(world.Approver)).Single(i => i.GetProperty("id").GetString() == actionId);
        Assert.True(item.GetProperty("requiresPrivilege").GetBoolean());
        Assert.False(item.GetProperty("canApprove").GetBoolean());

        using var approve = await world.Approver.PostAsync($"/api/lari/approvals/background/{actionId}/approve", null, Ct);

        Assert.Equal(HttpStatusCode.Conflict, approve.StatusCode);
        Assert.Equal(0, world.Tools.PrivilegedCalls);
        // They may still withdraw it.
        Assert.Equal(HttpStatusCode.OK, (await world.Approver.PostAsJsonAsync($"/api/lari/approvals/background/{actionId}/cancel", new { }, Ct)).StatusCode);
    }

    [Fact]
    public async Task APermissionRevokedAfterTheRequest_FailsTheActionWithAClearError_AndTheToolNeverRuns()
    {
        await using var world = await World.CreateAsync();
        var run1 = await world.StartAsync(world.Owner, "mail ana@example.com");
        await world.WaitForTerminalAsync(run1);
        var actionId = JsonDocument.Parse(world.Chat.LastToolResult()).RootElement.GetProperty("actionId").GetString()!;

        // The requesting user loses the permission the tool needs before the approval is acted on.
        var memberships = world.Services.GetRequiredService<ITenantMembershipStore>();
        var membership = (await memberships.GetAsync(world.OwnerId, "default", Ct))!;
        await memberships.UpsertAsync(membership with { ProfileIds = [] }, Ct);

        Assert.Equal(HttpStatusCode.OK, (await world.Approver.PostAsync($"/api/lari/approvals/background/{actionId}/approve", null, Ct)).StatusCode);
        var detail = await world.WaitForStatusAsync(world.Approver, actionId, "Failed");
        Assert.Equal(0, world.Tools.SendCalls);
        Assert.Equal("authorization_denied", detail.GetProperty("action").GetProperty("errorCode").GetString());
        Assert.False(string.IsNullOrWhiteSpace(detail.GetProperty("action").GetProperty("error").GetString()));
    }

    [Fact]
    public async Task TheListEndpoint_FiltersByViewStatusToolAndPages()
    {
        await using var world = await World.CreateAsync();
        var ids = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var run = await world.StartAsync(world.Owner, $"mail user{i}@example.com");
            await world.WaitForTerminalAsync(run);
            ids.Add(JsonDocument.Parse(world.Chat.LastToolResult()).RootElement.GetProperty("actionId").GetString()!);
        }

        Assert.Equal(HttpStatusCode.OK, (await world.Approver.PostAsync($"/api/lari/approvals/background/{ids[0]}/approve", null, Ct)).StatusCode);
        await world.WaitForStatusAsync(world.Approver, ids[0], "Succeeded");

        var firstPage = await world.Approver.GetFromJsonAsync<JsonElement>("/api/lari/approvals/background?view=pending&limit=1", JsonOptions, Ct);
        Assert.Single(firstPage.GetProperty("items").EnumerateArray());
        Assert.True(firstPage.GetProperty("hasMore").GetBoolean());
        var secondPage = await world.Approver.GetFromJsonAsync<JsonElement>("/api/lari/approvals/background?view=pending&limit=1&offset=1", JsonOptions, Ct);
        Assert.False(secondPage.GetProperty("hasMore").GetBoolean());
        Assert.NotEqual(
            firstPage.GetProperty("items")[0].GetProperty("id").GetString(),
            secondPage.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.Equal(2, (await world.PendingAsync(world.Approver)).Count);
        Assert.Single(await world.HistoryAsync(world.Approver));
        var byStatus = await world.Approver.GetFromJsonAsync<JsonElement>("/api/lari/approvals/background?status=Succeeded,Rejected", JsonOptions, Ct);
        Assert.Single(byStatus.GetProperty("items").EnumerateArray());
        var byTool = await world.Approver.GetFromJsonAsync<JsonElement>("/api/lari/approvals/background?tool=send", JsonOptions, Ct);
        Assert.Equal(3, byTool.GetProperty("items").GetArrayLength());
        var noTool = await world.Approver.GetFromJsonAsync<JsonElement>("/api/lari/approvals/background?tool=nothing", JsonOptions, Ct);
        Assert.Empty(noTool.GetProperty("items").EnumerateArray());

        Assert.Equal(HttpStatusCode.BadRequest, (await world.Approver.GetAsync("/api/lari/approvals/background?status=bogus", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await world.Approver.GetAsync("/api/lari/approvals/background?view=nope", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await world.Approver.GetAsync("/api/lari/approvals/background?limit=0", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await world.Approver.GetAsync("/api/lari/approvals/background?offset=-1", Ct)).StatusCode);
    }

    // ------------------------------------------------------------------------------------------------------------------------

    private sealed class BackgroundTools
    {
        private int _send;
        private int _privileged;
        private int _ping;
        public int SendCalls => Volatile.Read(ref _send);
        public int PrivilegedCalls => Volatile.Read(ref _privileged);
        public int PingCalls => Volatile.Read(ref _ping);

        [LariTool(SendTool, Risk = ToolRisk.Write, RequiresApproval = true, ExecutionMode = ToolExecutionMode.Background, RequiredPermissions = [SendPermission])]
        public string Send(string to) { Interlocked.Increment(ref _send); return ToolOutput; }

        [LariTool(PrivilegedTool, Risk = ToolRisk.Privileged, RequiresApproval = true, ExecutionMode = ToolExecutionMode.Background)]
        public string Privileged(string to) { Interlocked.Increment(ref _privileged); return "privileged-done"; }

        [LariTool(PingTool, Risk = ToolRisk.ReadOnly, ExecutionMode = ToolExecutionMode.Background)]
        public string Ping(string host) { Interlocked.Increment(ref _ping); return $"{host} is up"; }
    }

    /// <summary>Calls the tool the user's message asks for, then answers; remembers every model request and the last tool result it saw.</summary>
    private sealed class ScriptedChatClient : IChatClient
    {
        private readonly object _gate = new();
        private readonly List<IReadOnlyList<ChatMessage>> _requests = [];

        public IReadOnlyList<IReadOnlyList<ChatMessage>> Requests { get { lock (_gate) return _requests.ToArray(); } }

        public string LastToolResult()
        {
            var last = Requests[^1];
            return last.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Last().Result?.ToString() ?? string.Empty;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ack")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var snapshot = messages.ToArray();
            lock (_gate) _requests.Add(snapshot);

            var lastUser = Array.FindLastIndex(snapshot, m => m.Role == ChatRole.User);
            var text = lastUser >= 0 ? snapshot[lastUser].Text : string.Empty;
            var answered = snapshot.Skip(Math.Max(0, lastUser)).SelectMany(m => m.Contents).OfType<FunctionResultContent>().Any();
            if (!answered)
            {
                var call = text switch
                {
                    var t when t.StartsWith("mail ", StringComparison.Ordinal) => Call(SendTool, new() { ["to"] = t[5..] }),
                    "priv" => Call(PrivilegedTool, new() { ["to"] = "ops@example.com" }),
                    var t when t.StartsWith("ping ", StringComparison.Ordinal) => Call(PingTool, new() { ["host"] = t[5..] }),
                    var t when t.StartsWith("status ", StringComparison.Ordinal) => Call("get_background_action", new() { ["actionId"] = t[7..] }),
                    "list" => Call("list_background_actions", new()),
                    _ => null
                };
                if (call is not null)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, [call]);
                    yield break;
                }
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, "ack");
        }

        private static FunctionCallContent Call(string tool, Dictionary<string, object?> args)
            => new("call-" + Guid.NewGuid().ToString("N"), tool, args);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ChatProvider(IChatClient client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => client;
        public IReadOnlyList<string> GetRegisteredClientNames() => ["openrouter"];
        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IChatClient?>(client);
    }

    private sealed class Factory(IChatClient client) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("LARI_ENCRYPTION_KEY", "test-key-with-more-than-thirty-two-characters");
            builder.UseSetting("Agent:WorkingDirectory", Path.Combine(Path.GetTempPath(), "l4ri-background-tools-tests"));
            builder.UseSetting("Frontend:BaseUrl", string.Empty);
            builder.UseSetting("Authentication:TenantBootstrapAllowlist", "default");
            builder.UseSetting("Lari:Runtime:BackgroundActions:PollInterval", "00:00:00.100");
            builder.UseSetting("Lari:Runtime:BackgroundActions:SweepInterval", "00:00:01");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new ChatProvider(client));
            });
        }
    }

    private sealed class World : IAsyncDisposable
    {
        private readonly Factory _factory;
        private HttpClient? _foreign;

        public ScriptedChatClient Chat { get; }
        public BackgroundTools Tools { get; }
        public Guid AgentId { get; }
        public HttpClient Admin { get; }
        public HttpClient Approver { get; private set; } = null!;
        public HttpClient Owner { get; private set; } = null!;
        public HttpClient Other { get; private set; } = null!;
        public string OwnerId { get; private set; } = string.Empty;
        public string ApproverId { get; private set; } = string.Empty;
        public IServiceProvider Services => _factory.Services;
        public ISecurityAuditStore Audit => _factory.Services.GetRequiredService<ISecurityAuditStore>();

        private World(Factory factory, ScriptedChatClient chat, HttpClient admin, Guid agentId, BackgroundTools tools)
        {
            _factory = factory;
            Chat = chat;
            Admin = admin;
            AgentId = agentId;
            Tools = tools;
        }

        public static async Task<World> CreateAsync()
        {
            var chat = new ScriptedChatClient();
            var factory = new Factory(chat);
            var admin = await CoreApiTestTenant.CreateAsync(factory);
            var tools = new BackgroundTools();
            await factory.Services.GetRequiredService<InMemoryToolRegistry>().RegisterAsync(tools.GetType(), tools, "background-test", Ct);
            await factory.Services.GetRequiredService<IModuleEnablementStore>().UpsertAsync(
                new ModuleEnablementRecord(admin.TenantId, "background-test", true, DateTimeOffset.UtcNow, "test"), Ct);
            using (var module = await admin.Client.PutAsJsonAsync("/api/admin/modules/openrouter", new { isEnabled = true }, Ct))
            {
                Assert.Equal(HttpStatusCode.OK, module.StatusCode);
            }

            using var create = await admin.Client.PostAsJsonAsync("/api/admin/agents", new
            {
                name = "background-agent",
                description = "Background tools journey agent",
                systemPrompt = "You are a deterministic test agent.",
                chatClientName = "openrouter",
                modelId = "openai/gpt-4o-mini",
                temperature = 0.5,
                topP = 1.0,
                topK = 40,
                maxOutputTokens = 512,
                isEnabled = true,
                toolNames = new[] { SendTool, PrivilegedTool, PingTool },
                knowledgeBases = Array.Empty<string>(),
                tags = new[] { "background-test" }
            }, Ct);
            Assert.True(create.StatusCode == HttpStatusCode.Created, await create.Content.ReadAsStringAsync(Ct));
            using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(Ct));
            var agentId = created.RootElement.GetProperty("id").GetGuid();

            var result = new World(factory, chat, admin.Client, agentId, tools);
            result.Approver = await result.ProfileClientAsync("approver", [BuiltInAccessProfiles.AdministratorId], [SendPermission]);
            result.ApproverId = await IdOfAsync(result.Approver);
            result.Owner = await result.ProfileClientAsync("owner", [], [LariPermissions.RunsExecute, LariPermissions.ToolsExecute, SendPermission]);
            result.OwnerId = await IdOfAsync(result.Owner);
            result.Other = await result.ProfileClientAsync("other", [], [LariPermissions.RunsExecute, LariPermissions.ToolsExecute, SendPermission]);
            return result;
        }

        private static async Task<string> IdOfAsync(HttpClient client)
            => (await client.GetFromJsonAsync<JsonElement>("/api/auth/me", JsonOptions, Ct)).GetProperty("userId").GetString()!;

        private async Task<HttpClient> ProfileClientAsync(string prefix, string[] profileIds, string[] permissions)
        {
            var ids = profileIds.ToList();
            if (permissions.Length > 0)
            {
                using var profile = await Admin.PostAsJsonAsync("/api/admin/access-profiles", new { name = $"{prefix} {Guid.NewGuid():N}", permissions }, Ct);
                Assert.Equal(HttpStatusCode.Created, profile.StatusCode);
                ids.Add((await profile.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("id").GetString()!);
            }

            var userName = $"{prefix}-{Guid.NewGuid():N}"[..28];
            using var create = await Admin.PostAsJsonAsync(
                "/api/auth/profiles",
                new { userName, email = $"{userName}@example.test", displayName = userName, password = Password, profileIds = ids },
                Ct);
            Assert.Equal(HttpStatusCode.OK, create.StatusCode);
            var client = _factory.CreateClient();
            using var login = await client.PostAsJsonAsync("/api/auth/login", new { tenantId = "default", identifier = userName, password = Password }, Ct);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var token = (await login.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("accessToken").GetString();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        public HttpClient CreateAnonymousClient() => _factory.CreateClient();

        public async Task<HttpClient> OtherTenantClientAsync()
        {
            using var tenant = await Admin.PostAsJsonAsync("/api/admin/tenants", new { tenantId = "tenant-b", displayName = "Tenant B" }, Ct);
            Assert.Equal(HttpStatusCode.Created, tenant.StatusCode);
            using var mode = await Admin.PutAsJsonAsync("/api/admin/tenants/mode", new { tenantMode = "MultiTenant" }, Ct);
            Assert.Equal(HttpStatusCode.OK, mode.StatusCode);
            var client = _factory.CreateClient();
            using var switched = await Admin.PostAsJsonAsync("/api/auth/switch-tenant", new { tenantId = "tenant-b" }, Ct);
            Assert.True(switched.IsSuccessStatusCode, $"Could not sign in to the other tenant ({(int)switched.StatusCode}).");
            var token = (await switched.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("accessToken").GetString();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            _foreign = client;
            return client;
        }

        public async Task<Guid> StartAsync(HttpClient client, string input)
        {
            using var response = await client.PostAsJsonAsync("/api/lari/runs", new { agentId = AgentId, input }, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            return (await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("runId").GetGuid();
        }

        public async Task<AgentRun> RunAsync(Guid runId)
            => (await _factory.Services.GetRequiredService<IRunStore>().GetAsync(new AgentRunId(runId), "default", Ct))!;

        public async Task<AgentRun> WaitForTerminalAsync(Guid runId)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                var run = await RunAsync(runId);
                if (run.State is AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled or AgentRunState.TimedOut) return run;
                await Task.Delay(50, timeout.Token);
            }
        }

        public async Task<JsonElement> GetAsync(HttpClient client, string actionId)
            => await client.GetFromJsonAsync<JsonElement>($"/api/lari/approvals/background/{actionId}", JsonOptions, Ct);

        public async Task<JsonElement> WaitForStatusAsync(HttpClient client, string actionId, string status)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                var detail = await GetAsync(client, actionId);
                if (detail.GetProperty("action").GetProperty("status").GetString() == status) return detail.Clone();
                await Task.Delay(50, timeout.Token);
            }
        }

        private static async Task<IReadOnlyList<JsonElement>> ItemsAsync(HttpClient client, string url)
        {
            var body = await client.GetFromJsonAsync<JsonElement>(url, JsonOptions, Ct);
            return body.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToList();
        }

        public Task<IReadOnlyList<JsonElement>> PendingAsync(HttpClient client) => ItemsAsync(client, "/api/lari/approvals/background?view=pending");

        public Task<IReadOnlyList<JsonElement>> HistoryAsync(HttpClient client) => ItemsAsync(client, "/api/lari/approvals/background?view=history");

        public Task<IReadOnlyList<JsonElement>> InlinePendingAsync(HttpClient client) => ItemsAsync(client, "/api/lari/approvals/pending");

        public async Task<IReadOnlyList<AgentRunEvent>> EventsAsync(Guid runId)
            => await _factory.Services.GetRequiredService<IAgentRunEventStore>().GetByRunAsync(new AgentRunId(runId), 0, Ct);

        public async ValueTask DisposeAsync()
        {
            _foreign?.Dispose();
            Approver?.Dispose();
            Owner?.Dispose();
            Other?.Dispose();
            Admin.Dispose();
            await _factory.DisposeAsync();
        }
    }
}
