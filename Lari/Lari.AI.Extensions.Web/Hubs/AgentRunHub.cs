using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Conversations.Publishing;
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
/// call <c>SubscribeRun</c> to follow a run, <c>ApproveTool</c>, <c>RejectTool</c> and <c>ResumeRun</c> to decide on a paused run, and
/// <c>AnswerUserQuestion</c> and <c>DismissUserQuestion</c> to respond to a question the run asked.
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
    private readonly RunDrainTracker? _drain;
    private readonly IEffectiveAccessResolver? _accessResolver;
    private readonly HubAccessWatcher? _accessWatcher;
    private readonly IChatSessionStore? _sessions;
    private readonly IChatMessageStore? _messages;
    private readonly SessionProgressTracker? _progress;
    private readonly IEnumerable<IToolDecisionObserver>? _observers;

    private readonly IEnumerable<IApprovalPreviewSource>? _previewSources;
    private readonly IEnumerable<IApprovalAccessCheck>? _accessChecks;
    private readonly IEnumerable<ICompanyViewRestriction>? _restrictions;
    private readonly IPermissionCatalog? _permissionCatalog;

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
    /// <param name="sessions">Optional store of the conversations; without it <c>SubscribeSession</c> is refused.</param>
    /// <param name="messages">Optional store of the messages, replayed to a new session subscription.</param>
    /// <param name="progress">Optional tracker of job progress, replayed to a new session subscription.</param>
    /// <param name="drain">Optional tracker that makes a stopping host wait for the resumed run.</param>
    /// <param name="observers">Told after a decision, for example to close a channel approval prompt.</param>
    /// <param name="previewSources">Optional module previews; an approval is refused when the target of the call no longer exists.</param>
    /// <param name="accessChecks">Optional host rules that decide whether the approver reaches what the action belongs to.</param>
    /// <param name="restrictions">Optional host rules about who sees only their own part of the company; they follow their own runs only.</param>
    /// <param name="permissionCatalog">Tells the grant-restricted permissions; without it the Administrator role alone approves nothing of a module.</param>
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
        HubAccessWatcher? accessWatcher = null,
        IChatSessionStore? sessions = null,
        IChatMessageStore? messages = null,
        SessionProgressTracker? progress = null,
        RunDrainTracker? drain = null,
        IEnumerable<IToolDecisionObserver>? observers = null,
        IEnumerable<IApprovalPreviewSource>? previewSources = null,
        IEnumerable<IApprovalAccessCheck>? accessChecks = null,
        IEnumerable<ICompanyViewRestriction>? restrictions = null,
        IPermissionCatalog? permissionCatalog = null)
    {
        _permissionCatalog = permissionCatalog;
        _restrictions = restrictions;
        _previewSources = previewSources;
        _accessChecks = accessChecks;
        _observers = observers;
        _drain = drain;
        _sessions = sessions;
        _messages = messages;
        _progress = progress;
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
        try
        {
            await SubscribeRunCoreAsync(runId, afterSequence);
        }
        // The client closed or reloaded the page. Left to propagate, SignalR logs it as a failed hub method at error level.
        catch (OperationCanceledException) when (Context.ConnectionAborted.IsCancellationRequested)
        {
        }
    }

    private async Task SubscribeRunCoreAsync(Guid runId, long? afterSequence)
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

    /// <summary>The most messages one <see cref="SubscribeSession"/> replays.</summary>
    public const int MaxSessionReplay = 200;

    /// <summary>
    /// Follows a conversation: the connection receives <c>OnSessionEvent</c> for every message a host module publishes into it and for the
    /// progress of its jobs. The caller must own the session of their tenant (the rule of the sessions controller); a missing session and
    /// someone else's fail the same way, with <see cref="HubException"/>. The call joins the session's group first and then replays, so nothing
    /// published in between is lost (the client drops a message it already shows, by id), and it **returns** once the replay is sent: unlike
    /// <see cref="SubscribeRun"/> it does not occupy the connection, which handles one invocation at a time.
    /// </summary>
    /// <param name="sessionId">The conversation.</param>
    /// <param name="afterSequence">The largest message <c>sequence</c> the client already shows; the <b>published</b> messages after it (at most <see cref="MaxSessionReplay"/>) are replayed as <c>MessageAppended</c>. Messages a run wrote are not replayed: the run stream delivers those. Null replays from the start.</param>
    public async Task SubscribeSession(Guid sessionId, long? afterSequence = null)
    {
        var tenantId = TenantOf();
        await EnsureSessionAccessAsync(sessionId, tenantId);
        await Groups.AddToGroupAsync(Context.ConnectionId, SessionChannel.GroupName(tenantId, sessionId), Context.ConnectionAborted);

        var token = Context.ConnectionAborted;
        if (_messages is not null)
        {
            var missed = await _messages.GetAfterAsync(sessionId, tenantId, Math.Max(afterSequence ?? 0, 0), MaxSessionReplay, token);
            foreach (var message in missed)
            {
                if (!SessionHistory.IsPublished(message))
                {
                    continue;
                }

                await Clients.Caller.SendAsync(
                    SessionChannel.ClientMethod,
                    new SessionEventWire(SessionEventTypes.MessageAppended, sessionId, SessionMessageWire.From(message)),
                    token);
            }
        }

        foreach (var update in _progress is null ? [] : await _progress.SnapshotAsync(tenantId, sessionId, token))
        {
            await Clients.Caller.SendAsync(
                SessionChannel.ClientMethod,
                new SessionEventWire(SessionEventTypes.MediaJobProgress, sessionId, Progress: SessionProgressWire.From(update)),
                token);
        }
    }

    /// <summary>Stops following a conversation. Idempotent; a connection that is not subscribed is left alone.</summary>
    /// <param name="sessionId">The conversation.</param>
    public Task UnsubscribeSession(Guid sessionId)
        => Groups.RemoveFromGroupAsync(Context.ConnectionId, SessionChannel.GroupName(TenantOf(), sessionId), Context.ConnectionAborted);

    /// <summary>The caller's current access must still reach their own conversation; the same refusal for a missing session and someone else's.</summary>
    private async ValueTask EnsureSessionAccessAsync(Guid sessionId, string tenantId)
    {
        const string refusal = "Session not found or access denied.";
        if (_sessions is null)
        {
            throw new HubException(refusal);
        }

        var userId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        var principal = await CurrentPrincipalAsync();
        var session = await _sessions.GetAsync(sessionId, tenantId, Context.ConnectionAborted);
        if (principal is null
            || session is null
            || !string.Equals(session.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(session.UserId) && !string.Equals(session.UserId, userId, StringComparison.Ordinal)))
        {
            throw new HubException(refusal);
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
        var reloaded = new HashSet<Guid>();
        var replay = await ReplayHistoryAsync(streamRunId, agentRunId, nested, lastReplayedSequence, [], token);
        lastReplayedSequence = replay.LastSequence;
        if (replay.NestedTerminalReplayed)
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
        var subscribeAgain = true;
        while (subscribeAgain)
        {
            subscribeAgain = false;
            try
            {
                await foreach (var evt in _eventBus.SubscribeAsync(
                    streamRunId,
                    lastReplayedSequence,
                    token))
                {
                    if (evt.Type == AgentRunEventType.HistoryReloadRequired)
                    {
                        // The live stream was cut or dropped events under pressure: what it lacks is read from the durable store,
                        // up to the sequence the bus named (the store may trail the bus by the observer's delay).
                        replay = await ReloadHistoryAsync(streamRunId, agentRunId, nested, lastReplayedSequence, evt.Sequence, reloaded, token);
                        lastReplayedSequence = replay.LastSequence;
                        if (replay.NestedTerminalReplayed)
                        {
                            return;
                        }

                        continue;
                    }

                    if (reloaded.Remove(evt.EventId))
                    {
                        continue;
                    }

                    lastReplayedSequence = Math.Max(lastReplayedSequence, evt.Sequence);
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
                            return;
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
                        return;
                    }
                }
            }
            catch (RunEventSubscriberFellBehindException)
            {
                // The bus stopped holding events for a reader that did not keep up: the same recovery as a cut stream.
                replay = await ReloadHistoryAsync(streamRunId, agentRunId, nested, lastReplayedSequence, 0, reloaded, token);
                lastReplayedSequence = replay.LastSequence;
                if (replay.NestedTerminalReplayed)
                {
                    return;
                }

                subscribeAgain = true;
            }
        }
    }

    /// <summary>How long a reload waits for the durable store to reach the sequence the bus named, and how often it looks.</summary>
    private static readonly TimeSpan ReloadWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReloadPoll = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Reads the events after <paramref name="afterSequence"/> from the durable store and sends them (only the nested run's own when the
    /// subscription is to a nested run) until the store reaches <paramref name="throughSequence"/> or the wait ends.
    /// </summary>
    private async Task<(long LastSequence, bool NestedTerminalReplayed)> ReloadHistoryAsync(
        AgentRunId streamRunId,
        AgentRunId agentRunId,
        bool nested,
        long afterSequence,
        long throughSequence,
        HashSet<Guid> sent,
        CancellationToken token)
    {
        var last = afterSequence;
        var deadline = DateTimeOffset.UtcNow + ReloadWait;
        while (true)
        {
            var replay = await ReplayHistoryAsync(streamRunId, agentRunId, nested, last, sent, token);
            last = replay.LastSequence;
            if (replay.NestedTerminalReplayed || last >= throughSequence || DateTimeOffset.UtcNow >= deadline)
            {
                return (last, replay.NestedTerminalReplayed);
            }

            await Task.Delay(ReloadPoll, token);
        }
    }

    /// <summary>
    /// Sends the stored events after <paramref name="afterSequence"/> and returns the highest sequence read and whether the nested run's
    /// terminal event was among them. The ids of the events sent are added to <paramref name="sent"/> so the live tail, which may still
    /// hold some of them, does not send them twice.
    /// </summary>
    private async Task<(long LastSequence, bool NestedTerminalReplayed)> ReplayHistoryAsync(
        AgentRunId streamRunId,
        AgentRunId agentRunId,
        bool nested,
        long afterSequence,
        HashSet<Guid> sent,
        CancellationToken token)
    {
        var last = afterSequence;
        var nestedTerminalReplayed = false;
        var history = await _eventStore.GetByRunAsync(TenantOf(), streamRunId, afterSequence, token);
        foreach (var evt in history)
        {
            last = Math.Max(last, evt.Sequence);
            if (nested && !BelongsToNestedRun(evt, agentRunId))
            {
                continue;
            }

            await Clients.Caller.SendAsync("OnEvent", Lari.AI.Api.Serialization.RunEventWireCasing.Normalize(evt), token);
            sent.Add(evt.EventId);
            nestedTerminalReplayed |= nested && IsTerminalEvent(evt.Type);
        }

        return (last, nestedTerminalReplayed);
    }

    /// <summary>
    /// True when the caller, as the current effective access sees them, may still follow the run: the owner, or a holder of
    /// <c>lari.runs.manage_all</c>. The same rule as <see cref="EnsureRunAccessAsync"/>, without reading the run again.
    /// </summary>
    private async ValueTask<bool> MayStillFollowAsync(AgentRun run)
    {
        var principal = await CurrentPrincipalAsync();
        var userId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        return principal is not null
            && ((!string.IsNullOrWhiteSpace(run.UserId) && string.Equals(run.UserId, userId, StringComparison.Ordinal))
                || (LariAuthorization.Has(principal, LariPermissions.RunsManageAll)
                    && !await CompanyViewRestriction.AppliesAsync(_restrictions, run.TenantId, userId, Context.ConnectionAborted)));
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
            or AgentRunState.TimedOut
            or AgentRunState.Capped;

    /// <summary>
    /// Approves the tool call a run is paused on and resumes the run in the background. The caller must be able to reach the run, and approving
    /// a privileged call also needs <c>lari.tools.privileged</c> (read from the current access). The decision is audited and published as an
    /// <c>ApprovalDecided</c> run event. Throws <see cref="HubException"/> for an invalid id, a run that is not found or not reachable, or a
    /// missing privileged permission; the runtime's own refusal of the decision also propagates to the caller.
    /// </summary>
    /// <param name="runId">The run id, as a GUID string.</param>
    /// <param name="toolCallId">The id of the pending tool call.</param>
    /// <returns>A task that completes once the decision is recorded and the resume has been started.</returns>
    public Task ApproveTool(string runId, string toolCallId) => ApproveToolWithValues(runId, toolCallId, null);

    /// <summary>
    /// Approves like <see cref="ApproveTool"/> with the statements the tool's approval requirement asks for. Missing or invalid
    /// statements throw <see cref="HubException"/> and nothing is recorded.
    /// </summary>
    /// <param name="runId">The run id, as a GUID string.</param>
    /// <param name="toolCallId">The id of the pending tool call.</param>
    /// <param name="values">The statements, keyed by field name.</param>
    /// <returns>A task that completes once the decision is recorded and the resume has been started.</returns>
    public async Task ApproveToolWithValues(string runId, string toolCallId, Dictionary<string, string>? values)
    {
        if (!Guid.TryParse(runId, out var parsedRunId)
            || string.IsNullOrWhiteSpace(toolCallId))
        {
            throw new HubException("A valid run id and tool call id are required.");
        }

        var run = await EnsureRunAccessAsync(new AgentRunId(parsedRunId));
        // The access is read again for this call: the permissions of the tool here, the privileged one below.
        var principal = await CurrentPrincipalAsync() ?? throw new HubException("Run not found or access denied.");
        switch (await ApproverAccess.RefusalAsync(
            _runStore, _toolRegistry, _previewSources, principal, run, TenantOf(), toolCallId, Context.ConnectionAborted, _permissionCatalog))
        {
            case ApprovalRefusal.NoModuleAccess:
                throw new HubException(ApproverAccess.NoModuleAccessMessage);
            case ApprovalRefusal.TargetMissing:
                throw new HubException($"{ApproverAccess.TargetMissingCode}: {ApproverAccess.TargetMissingMessage}");
        }

        await DecideAsync(new ToolDecision(run, toolCallId, TenantOf(), CurrentUserId(), Approve: true)
        {
            Values = values,
            MayApprovePrivileged = PrivilegedApprovalPolicy.MayApprovePrivileged(principal)
        });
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

        var run = await EnsureRunAccessAsync(new AgentRunId(parsedRunId));
        await DecideAsync(new ToolDecision(run, toolCallId, TenantOf(), CurrentUserId(), Approve: false) { Reason = reason });
    }

    /// <summary>Takes the decision on the shared path and turns a refusal into what the hub throws.</summary>
    private async Task DecideAsync(ToolDecision decision)
    {
        var service = new ToolDecisionService(
            _runtime, _runStore, new BackgroundResumer(this), _toolRegistry, _audit, _decisionNotifier, _observers,
            accessChecks: _accessChecks);
        // The token of the connection is not passed: a client that goes away must not undo a decision being recorded.
        var result = await service.DecideAsync(
            decision with { PermissionCeiling = Context.User is { } user ? PermissionCeilings.FromPrincipal(user) : null },
            CancellationToken.None);
        switch (result.Status)
        {
            case ToolDecisionStatus.Ok:
                return;
            case ToolDecisionStatus.AttestationRequired:
                throw new HubException($"{Lari.AI.Core.Tools.Domain.ApprovalAttestationException.Code}: {result.Message}");
            default:
                if (result.Error is { } error)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
                }

                throw new HubException(result.Message ?? "The decision was refused.");
        }
    }

    private sealed class BackgroundResumer(AgentRunHub hub) : IDecidedRunResumer
    {
        public void Resume(AgentRunId runId, string tenantId) => hub.StartResume(runId, runId.Value.ToString(), tenantId);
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

        // A root run that waits on a delegated specialist is resumed through that child, whose completion continues the root.
        var resumeTarget = await DelegatedApproval.ResolveAsync(_runStore, agentRunId, TenantOf(), null, Context.ConnectionAborted);
        await LimitToCallerAsync(resumeTarget, TenantOf());
        StartResume(resumeTarget, resumeTarget.Value.ToString(), TenantOf());
    }

    /// <summary>
    /// Answers the question a run is paused on and resumes the run in the background. Only the user who owns the run may answer. Throws
    /// <see cref="HubException"/> for an invalid id, a run that is not the caller's, answers that do not fit the questions, or a call
    /// that is not awaiting an answer.
    /// </summary>
    /// <param name="runId">The run id, as a GUID string; a root run reaches a delegated specialist's question.</param>
    /// <param name="toolCallId">The id of the pending tool call.</param>
    /// <param name="answers">One answer per question, in the order they were asked.</param>
    public Task AnswerUserQuestion(string runId, string toolCallId, UserQuestionAnswerInput[] answers)
        => RespondToUserQuestionAsync(
            runId,
            toolCallId,
            (target, tenantId) => _runtime.AnswerUserQuestionAsync(
                target, tenantId, toolCallId, UserQuestionAnswerInput.ToAnswers(answers), CancellationToken.None));

    /// <summary>Skips the question a run is paused on, so the agent goes on without an answer. Fails like <see cref="AnswerUserQuestion"/>.</summary>
    /// <param name="runId">The run id, as a GUID string.</param>
    /// <param name="toolCallId">The id of the pending tool call.</param>
    public Task DismissUserQuestion(string runId, string toolCallId)
        => RespondToUserQuestionAsync(
            runId,
            toolCallId,
            (target, tenantId) => _runtime.DismissUserQuestionAsync(target, tenantId, toolCallId, CancellationToken.None));

    private async Task RespondToUserQuestionAsync(string runId, string toolCallId, Func<AgentRunId, string, Task> respond)
    {
        if (!Guid.TryParse(runId, out var parsedRunId)
            || string.IsNullOrWhiteSpace(toolCallId))
        {
            throw new HubException("A valid run id and tool call id are required.");
        }

        var agentRunId = new AgentRunId(parsedRunId);
        var run = await EnsureRunAccessAsync(agentRunId);
        // Seeing a run of someone else (lari.runs.manage_all) does not allow answering for them.
        if (string.IsNullOrWhiteSpace(run.UserId) || !string.Equals(run.UserId, CurrentUserId(), StringComparison.Ordinal))
        {
            throw new HubException("Run not found or access denied.");
        }

        var tenantId = TenantOf();
        var target = await DelegatedApproval.ResolveAsync(_runStore, agentRunId, tenantId, toolCallId, Context.ConnectionAborted);
        await LimitToCallerAsync(target, tenantId);
        try
        {
            await respond(target, tenantId);
        }
        catch (Exception exception) when (exception is UserQuestionAnswerException or InvalidOperationException)
        {
            throw new HubException(exception.Message);
        }

        StartResume(target, target.Value.ToString(), tenantId);
    }

    /// <summary>Keeps the run within a narrowed access token before the token lets it go on (<see cref="DecisionCeiling"/>).</summary>
    private async Task LimitToCallerAsync(AgentRunId runId, string tenantId)
    {
        var ceiling = Context.User is { } user ? PermissionCeilings.FromPrincipal(user) : null;
        if (!await DecisionCeiling.TryApplyAsync(_runStore, runId, tenantId, ceiling, Context.ConnectionAborted))
        {
            throw new HubException(DecisionCeiling.Refused);
        }
    }

    private void StartResume(AgentRunId agentRunId, string runId, string tenantId)
    {
        // A Hub invocation may finish before this background task starts. Keep request-scoped Hub.Context out of
        // the worker: the tenant was read by the caller.
        _ = Task.Run(() => BackgroundRunDispatch.RunAsync(
            _orchestrator, _runStore, _eventBus, _logger, agentRunId, tenantId, _drain));
    }

    private string? CurrentUserId() => Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);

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
            || ((string.IsNullOrWhiteSpace(run.UserId) || !string.Equals(run.UserId, userId, StringComparison.Ordinal))
                && (!managesAllRuns
                    || await CompanyViewRestriction.AppliesAsync(_restrictions, tenantId, userId, Context.ConnectionAborted)))
            // Another person's run holds its requests and arguments: the host's brand or company rules apply to every use of it.
            || !await Lari.AI.Api.Controllers.ApproverAccess.MayShowRunAsync(_accessChecks, principal, run, _eventStore, Context.ConnectionAborted))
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
