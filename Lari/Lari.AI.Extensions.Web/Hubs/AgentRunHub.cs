using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using System.Security.Claims;

namespace Lari.AI.Api.Hubs;

/// <summary>
/// SignalR hub of the agent runs. Every connection must be authenticated (<c>[Authorize]</c>) and carry a tenant claim. Each call resolves
/// the caller's current access again and only reaches a run of the caller's tenant that the caller owns or may see with
/// <c>lari.runs.manage_all</c>; anything else fails with a <see cref="HubException"/> saying the run was not found or access denied. Clients
/// call <c>SubscribeRun</c> to follow a run, and <c>ApproveTool</c>, <c>RejectTool</c> and <c>ResumeRun</c> to decide on a paused run.
/// </summary>
[Authorize]
public sealed class AgentRunHub : Hub
{
    private readonly IAgentRuntime _runtime;
    private readonly IAgentRunOrchestrator _orchestrator;
    private readonly IRunEventBus _eventBus;
    private readonly IAgentRunEventStore _eventStore;
    private readonly IRunStore _runStore;
    private readonly ILogger<AgentRunHub> _logger;
    private readonly ISecurityAuditStore? _audit;
    private readonly IToolRegistry? _toolRegistry;
    private readonly ApprovalDecisionNotifier? _decisionNotifier;
    private readonly IEffectiveAccessResolver? _accessResolver;
    private readonly HubAccessWatcher? _accessWatcher;

    /// <summary>Creates the hub; one instance serves each invocation.</summary>
    /// <param name="runtime">Records approvals and rejections on the run.</param>
    /// <param name="orchestrator">Resumes a run in the background.</param>
    /// <param name="eventBus">Live run event bus followed by subscriptions.</param>
    /// <param name="eventStore">Durable event history replayed to a new subscription.</param>
    /// <param name="runStore">Loads runs for the access check.</param>
    /// <param name="logger">Logger of the hub.</param>
    /// <param name="audit">Optional security audit store for tool approval decisions.</param>
    /// <param name="toolRegistry">Optional registry used to decide whether a call is privileged.</param>
    /// <param name="decisionNotifier">Optional publisher of the <c>ApprovalDecided</c> run event.</param>
    /// <param name="accessResolver">Optional resolver of the caller's current effective access; without it the principal of the connection is used.</param>
    /// <param name="accessWatcher">Optional watcher that aborts connections and ends subscriptions when access changes.</param>
    public AgentRunHub(
        IAgentRuntime runtime,
        IAgentRunOrchestrator orchestrator,
        IRunEventBus eventBus,
        IAgentRunEventStore eventStore,
        IRunStore runStore,
        ILogger<AgentRunHub> logger,
        ISecurityAuditStore? audit = null,
        IToolRegistry? toolRegistry = null,
        ApprovalDecisionNotifier? decisionNotifier = null,
        IEffectiveAccessResolver? accessResolver = null,
        HubAccessWatcher? accessWatcher = null)
    {
        _accessResolver = accessResolver;
        _accessWatcher = accessWatcher;
        _runtime = runtime;
        _orchestrator = orchestrator;
        _eventBus = eventBus;
        _eventStore = eventStore;
        _runStore = runStore;
        _logger = logger;
        _audit = audit;
        _toolRegistry = toolRegistry;
        _decisionNotifier = decisionNotifier;
    }

    /// <summary>Registers the connection with the access watcher, when there is one.</summary>
    public override Task OnConnectedAsync()
    {
        _accessWatcher?.Register(Context);
        return base.OnConnectedAsync();
    }

    /// <summary>Unregisters the connection from the access watcher, which also ends its run subscriptions.</summary>
    /// <param name="exception">The error that closed the connection, or null.</param>
    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _accessWatcher?.Unregister(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// Replays a run's full event history and then follows it live.
    /// Durable-store-first: history comes from IAgentRunEventStore, which has no
    /// retention window, rather than from IRunEventBus (the live/tail
    /// transport -- InMemoryRunEventBus drops history 10 minutes after a
    /// run completes; a completed run's Redis stream has no upper retention
    /// but no cross-run query either). The live bus is then only asked for
    /// whatever is newer than the highest sequence already replayed, so a
    /// reconnect after the bus's own history has fallen out of retention
    /// still replays correctly.
    ///
    /// <paramref name="runId"/> may be a nested delegated run's own id. History and the live
    /// tail are then both keyed by the run's root (the root stream carries the events projected
    /// from its children, in one sequence space, so <paramref name="afterSequence"/> is a
    /// root-stream sequence), and only the nested run's own events are forwarded: those whose
    /// SourceRunId (or RunId) is <paramref name="runId"/>. The root's own events, siblings and
    /// deeper descendants are dropped, in the replay and in the tail alike. A nested
    /// subscription ends after the replay when the run is already terminal, when the run's
    /// terminal event is seen, when a later event of the root shows the run has finished (the
    /// projection never copies a child's terminal event onto the root stream), or when the
    /// root stream completes. Subscribing to a root run id is unchanged.
    /// </summary>
    public async Task SubscribeRun(Guid runId, long? afterSequence = null)
    {
        var agentRunId = new AgentRunId(runId);
        var run = await EnsureRunAccessAsync(agentRunId);

        // The access is checked when the subscription starts, and again while it lives: the watcher ends the subscription when the user's
        // access changes so that they may no longer follow the run (also on a timer, for a host without the access cache), and the loop
        // below re-checks every few events. Ending is the same refusal a new subscription would get.
        using var ticket = _accessWatcher?.TrackRunSubscription(Context, run.UserId);
        var token = ticket?.Token ?? Context.ConnectionAborted;
        try
        {
            await FollowRunAsync(agentRunId, run, afterSequence, token);
        }
        catch (OperationCanceledException) when (ticket is { Revoked: true })
        {
            throw new HubException("Run not found or access denied.");
        }
    }

    /// <summary>How many live events pass between two checks that the subscriber may still follow the run.</summary>
    private const int LiveRecheckEveryEvents = 50;

    private async Task FollowRunAsync(AgentRunId agentRunId, AgentRun run, long? afterSequence, CancellationToken token)
    {

        var lastReplayedSequence = afterSequence ?? 0;
        // One id and one sequence space for history and tail: the root of a nested run.
        var nested = run.RootRunId is { } rootRunId && rootRunId != agentRunId;
        var streamRunId = nested ? run.RootRunId! : agentRunId;
        var history = await _eventStore.GetByRunAsync(streamRunId, lastReplayedSequence, token);
        var nestedTerminalReplayed = false;
        foreach (var evt in history)
        {
            lastReplayedSequence = Math.Max(lastReplayedSequence, evt.Sequence);
            if (nested && !BelongsToNestedRun(evt, agentRunId))
            {
                continue;
            }

            await Clients.Caller.SendAsync("OnEvent", Lari.AI.Api.Serialization.RunEventWireCasing.Normalize(evt), token);
            nestedTerminalReplayed |= nested && IsTerminalEvent(evt.Type);
        }

        if (nestedTerminalReplayed)
        {
            return;
        }

        // A run already in a terminal state will never publish anything
        // else -- IRunEventBus.SubscribeAsync only short-circuits on that
        // itself when its *own* history still contains the terminal event,
        // which is exactly what a durable-store-first replay is meant to
        // stop depending on (section 3.3). Skipping the live bus entirely
        // here avoids hanging forever waiting on a channel that will never
        // receive anything, once the bus's own copy of this run's history
        // has fallen out of retention.
        if (IsTerminal(run.State))
        {
            return;
        }

        var delivered = 0;
        await foreach (var evt in _eventBus.SubscribeAsync(
            streamRunId,
            lastReplayedSequence,
            token))
        {
            if (++delivered % LiveRecheckEveryEvents == 0 && !await MayStillFollowAsync(run))
            {
                throw new HubException("Run not found or access denied.");
            }

            if (!nested)
            {
                await Clients.Caller.SendAsync("OnEvent", Lari.AI.Api.Serialization.RunEventWireCasing.Normalize(evt), token);
                continue;
            }

            if (BelongsToNestedRun(evt, agentRunId))
            {
                await Clients.Caller.SendAsync("OnEvent", Lari.AI.Api.Serialization.RunEventWireCasing.Normalize(evt), token);
                if (IsTerminalEvent(evt.Type))
                {
                    break;
                }

                continue;
            }

            // The projection never copies a child's terminal event to the root stream. A later root event that is
            // not a streaming delta shows the parent has moved on, so a finished nested run ends the subscription
            // (every projected event of the child precedes it in the single root sequence).
            if (evt.Type is not (AgentRunEventType.OutputDeltaProduced or AgentRunEventType.ReasoningDeltaProduced)
                && await _runStore.GetAsync(agentRunId, TenantOf(), token) is { } current
                && IsTerminal(current.State))
            {
                break;
            }
        }
    }

    /// <summary>
    /// True when the caller, as the current effective access sees them, may still follow the run: the owner, or a holder of
    /// <c>lari.runs.manage_all</c>. The same rule as <see cref="EnsureRunAccessAsync"/>, without reading the run again.
    /// </summary>
    private async ValueTask<bool> MayStillFollowAsync(AgentRun run)
    {
        var principal = await CurrentPrincipalAsync();
        return principal is not null
            && (LariAuthorization.Has(principal, LariPermissions.RunsManageAll)
                || (!string.IsNullOrWhiteSpace(run.UserId)
                    && string.Equals(run.UserId, Context.User?.FindFirstValue(ClaimTypes.NameIdentifier), StringComparison.Ordinal)));
    }

    /// <summary>True when the event is the nested run's own: projected from it (SourceRunId) or published by it (RunId).</summary>
    private static bool BelongsToNestedRun(AgentRunEvent evt, AgentRunId nestedRunId)
        => evt.SourceRunId == nestedRunId || evt.RunId == nestedRunId;

    private static bool IsTerminalEvent(AgentRunEventType type)
        => type is AgentRunEventType.RunCompleted
            or AgentRunEventType.RunFailed
            or AgentRunEventType.RunCancelled
            or AgentRunEventType.BudgetExceeded
            or AgentRunEventType.ContextLimitExceeded;

    private static bool IsTerminal(AgentRunState state)
        => state is AgentRunState.Completed
            or AgentRunState.Failed
            or AgentRunState.Cancelled
            or AgentRunState.TimedOut;

    /// <summary>
    /// Approves the tool call a run is paused on and resumes the run in the background. The caller must be able to reach the run, and approving
    /// a privileged call also needs <c>lari.tools.privileged</c> (read from the current access). The decision is audited and published as an
    /// <c>ApprovalDecided</c> run event. Throws <see cref="HubException"/> for an invalid id, a run that is not found or not reachable, or a
    /// missing privileged permission; the runtime's own refusal of the decision also propagates to the caller.
    /// </summary>
    /// <param name="runId">The run id, as a GUID string.</param>
    /// <param name="toolCallId">The id of the pending tool call.</param>
    /// <returns>A task that completes once the decision is recorded and the resume has been started.</returns>
    public async Task ApproveTool(string runId, string toolCallId)
    {
        if (!Guid.TryParse(runId, out var parsedRunId)
            || string.IsNullOrWhiteSpace(toolCallId))
        {
            throw new HubException("A valid run id and tool call id are required.");
        }

        var agentRunId = new AgentRunId(parsedRunId);
        var run = await EnsureRunAccessAsync(agentRunId);

        // Approving a privileged call is a separate privilege from being able to see the run. The access is read again for this call.
        if (!PrivilegedApprovalPolicy.MayApprovePrivileged(await CurrentPrincipalAsync())
            && await PrivilegedApprovalPolicy.IsPrivilegedCallAsync(
                _toolRegistry, run, toolCallId, Context.ConnectionAborted))
        {
            throw new HubException("Approving a privileged tool call requires the privileged tools permission.");
        }

        var tenantId = TenantOf();
        var userId = CurrentUserId();
        var facts = await ToolApprovalAudit.DescribeCallAsync(_toolRegistry, run, toolCallId, Context.ConnectionAborted);
        await _runtime.ApproveToolAsync(agentRunId, tenantId, toolCallId, decidedBy: userId);
        await RecordDecisionAsync(SecurityAuditAction.ToolApprovalGranted, agentRunId, toolCallId, userId, facts: facts);
        await PublishDecisionAsync(run, toolCallId, approved: true, userId, reason: null);
        StartResume(agentRunId, runId, tenantId);
    }

    /// <summary>
    /// Rejects the tool call a run is paused on and resumes the run in the background; no privileged permission is needed to reject. Audited and
    /// published like <see cref="ApproveTool"/>, which also describes the failures.
    /// </summary>
    /// <param name="runId">The run id, as a GUID string.</param>
    /// <param name="toolCallId">The id of the pending tool call.</param>
    /// <param name="reason">Optional reason recorded with the decision.</param>
    /// <returns>A task that completes once the decision is recorded and the resume has been started.</returns>
    public async Task RejectTool(string runId, string toolCallId, string? reason = null)
    {
        if (!Guid.TryParse(runId, out var parsedRunId)
            || string.IsNullOrWhiteSpace(toolCallId))
        {
            throw new HubException("A valid run id and tool call id are required.");
        }

        var agentRunId = new AgentRunId(parsedRunId);
        var run = await EnsureRunAccessAsync(agentRunId);
        var tenantId = TenantOf();
        var userId = CurrentUserId();
        var facts = await ToolApprovalAudit.DescribeCallAsync(_toolRegistry, run, toolCallId, Context.ConnectionAborted);
        await _runtime.RejectToolAsync(agentRunId, tenantId, toolCallId, reason, decidedBy: userId);
        await RecordDecisionAsync(SecurityAuditAction.ToolApprovalRejected, agentRunId, toolCallId, userId, reason, facts);
        await PublishDecisionAsync(run, toolCallId, approved: false, userId, reason);
        StartResume(agentRunId, runId, tenantId);
    }

    /// <summary>
    /// Starts the continuation of a run in the background. The caller must be able to reach the run and the run must be waiting for approval (as for
    /// <c>POST api/lari/runs/{runId}/approvals/resume</c>, which answers 409). Throws <see cref="HubException"/> for an invalid id, a run that is not found
    /// or not reachable, or a run that is not in <c>WaitingForApproval</c>.
    /// </summary>
    /// <param name="runId">The run id, as a GUID string.</param>
    /// <returns>A task that completes once the resume has been started.</returns>
    public async Task ResumeRun(string runId)
    {
        if (!Guid.TryParse(runId, out var parsedRunId))
        {
            throw new HubException("A valid run id is required.");
        }

        var agentRunId = new AgentRunId(parsedRunId);
        var run = await EnsureRunAccessAsync(agentRunId);
        if (run.State != AgentRunState.WaitingForApproval)
        {
            throw new HubException("Run is not waiting for approval.");
        }

        StartResume(agentRunId, runId, TenantOf());
    }

    private void StartResume(AgentRunId agentRunId, string runId, string tenantId)
    {
        // A Hub invocation may finish before this background task starts. Keep request-scoped Hub.Context out of
        // the worker: the tenant was read by the caller.
        _ = Task.Run(() => BackgroundRunDispatch.RunAsync(
            _orchestrator, _runStore, _eventBus, _logger, agentRunId, tenantId));
    }

    /// <summary>
    /// Publishes the <c>ApprovalDecided</c> run event: it reaches the subscribers of every replica through the run event bus and is part of
    /// the run history (it replaces the group message that only reached the connections of this process). A failure never fails the decision,
    /// and a client that disconnects once the decision is recorded does not cancel the publish (or the resume that follows it).
    /// </summary>
    private async Task PublishDecisionAsync(AgentRun run, string toolCallId, bool approved, string? decidedBy, string? reason)
    {
        if (_decisionNotifier is not null)
        {
            await _decisionNotifier.PublishAsync(run, toolCallId, approved, decidedBy, reason, CancellationToken.None);
        }
    }

    private string? CurrentUserId() => Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);

    /// <summary>Records who approved or rejected a tool call of a run, so the decision is traceable.</summary>
    private Task RecordDecisionAsync(
        SecurityAuditAction action,
        AgentRunId agentRunId,
        string toolCallId,
        string? userId,
        string? reason = null,
        ToolApprovalAudit.CallFacts? facts = null)
        => ToolApprovalAudit.RecordAsync(
            _audit,
            action,
            Context.User?.FindFirstValue(LariClaimTypes.TenantId),
            userId,
            agentRunId.Value,
            toolCallId,
            Context.ConnectionAborted,
            reason,
            facts?.ToolName,
            facts?.Risk);

    private async ValueTask<AgentRun> EnsureRunAccessAsync(AgentRunId runId)
    {
        var run = await _runStore.GetAsync(runId, TenantOf(), Context.ConnectionAborted);
        var tenantId = Context.User?.FindFirstValue(LariClaimTypes.TenantId);
        var userId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        // A connection outlives the request that authenticated it, so the access is resolved again on every call: a user whose
        // profiles changed (or who was deactivated) is refused on the next call, not at the next reconnect.
        var principal = await CurrentPrincipalAsync();
        var managesAllRuns = LariAuthorization.Has(principal, LariPermissions.RunsManageAll);

        // A run with no owner (run.UserId empty) is not "anyone's to act
        // on" — matches ApprovalsController.CanAccessRunAsync: only a holder
        // of lari.runs.manage_all, or the run's own owner, may
        // approve/reject/resume or subscribe to it.
        if (run is null
            || principal is null
            || !string.Equals(run.TenantId, tenantId, StringComparison.Ordinal)
            || (!managesAllRuns
                && (string.IsNullOrWhiteSpace(run.UserId)
                    || !string.Equals(run.UserId, userId, StringComparison.Ordinal))))
        {
            throw new HubException("Run not found or access denied.");
        }

        return run;
    }
    private string TenantOf() => Context.User?.FindFirstValue(LariClaimTypes.TenantId) is { Length: > 0 } tenant ? tenant : throw new HubException("The connection has no tenant claim.");

    /// <summary>
    /// The caller as the current effective access sees them (roles, permissions, profiles), or null when they no longer have access. Without
    /// a resolver (a host that does not use access profiles) it is the principal of the connection.
    /// </summary>
    private async ValueTask<ClaimsPrincipal?> CurrentPrincipalAsync()
    {
        var user = Context.User;
        if (_accessResolver is null || user is null)
        {
            return user;
        }

        var tenantId = user.FindFirstValue(LariClaimTypes.TenantId);
        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (tenantId is null || userId is null)
        {
            return null;
        }

        var access = await _accessResolver.ResolveAsync(tenantId, userId, Context.ConnectionAborted);
        if (access is null)
        {
            return null;
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, access.UserId),
            new(LariClaimTypes.TenantId, access.TenantId)
        };
        claims.AddRange(access.Roles.Select(role => new Claim(ClaimTypes.Role, role)));
        claims.AddRange(access.Permissions.Select(permission => new Claim(LariClaimTypes.Permission, permission)));
        claims.AddRange(access.ProfileIds.Select(profileId => new Claim(LariClaimTypes.Profile, profileId)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "LariHub"));
    }
}
