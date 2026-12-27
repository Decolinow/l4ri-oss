using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.BackgroundActions;

/// <summary>
/// Publishes the run events and writes the security audit entries of a background action's life after the model turn: its decision,
/// its start and its end. The action outlives the run that asked for it, so these events are published on the run's stream after the
/// run may have ended; they carry a sequence above everything the run (and the event history) already holds. A failure to publish or
/// audit is logged and never changes the action, whose own record is the source of truth.
/// </summary>
public sealed class BackgroundActionNotifier(
    IRunEventBus eventBus,
    IAgentRunEventStore? eventStore = null,
    ISecurityAuditStore? audit = null,
    TimeProvider? clock = null,
    ILogger<BackgroundActionNotifier>? logger = null,
    RunSequenceLedger? sequenceLedger = null,
    IRunEventSequenceAllocator? sequenceAllocator = null,
    IEnumerable<IBackgroundApprovalObserver>? approvalObservers = null)
{
    private readonly IBackgroundApprovalObserver[] _approvalObservers = approvalObservers?.ToArray() ?? [];
    private readonly IRunEventSequenceAllocator _sequenceAllocator =
        sequenceAllocator ?? new LocalRunEventSequenceAllocator(sequenceLedger);
    private readonly SemaphoreSlim _sequenceGate = new(1, 1);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// Records that the action was approved: counts it, appends the run event and writes the audit entry.
    /// </summary>
    public async Task ApprovedAsync(BackgroundAction action, CancellationToken cancellationToken = default)
    {
        await NotifyAsync(
            Counted(action, LariDiagnostics.BackgroundStateApproved, LariDiagnostics.ApprovalOutcomeApproved, action.DecidedAt),
            AgentRunEventType.BackgroundActionApproved,
            SecurityAuditAction.BackgroundActionApproved,
            $"Background action {action.Id} ({action.ToolName}) was approved.",
            new { actionId = action.Id, toolName = action.ToolName, decidedBy = action.DecidedBy, reason = action.DecisionReason },
            action.DecidedBy,
            action.DecisionReason,
            cancellationToken).ConfigureAwait(false);
        await TellClosedAsync(action, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records that the action was rejected: counts it, appends the run event and writes the audit entry.
    /// </summary>
    public async Task RejectedAsync(BackgroundAction action, CancellationToken cancellationToken = default)
    {
        await NotifyAsync(
            Counted(action, LariDiagnostics.BackgroundStateRejected, LariDiagnostics.ApprovalOutcomeRejected, action.DecidedAt),
            AgentRunEventType.BackgroundActionRejected,
            SecurityAuditAction.BackgroundActionRejected,
            $"Background action {action.Id} ({action.ToolName}) was denied.",
            new { actionId = action.Id, toolName = action.ToolName, decidedBy = action.DecidedBy, reason = action.DecisionReason },
            action.DecidedBy,
            action.DecisionReason,
            cancellationToken).ConfigureAwait(false);
        await TellClosedAsync(action, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records that the action was cancelled: counts it, appends the run event and writes the audit entry.
    /// </summary>
    public async Task CancelledAsync(BackgroundAction action, CancellationToken cancellationToken = default)
    {
        await NotifyAsync(
            Counted(action, LariDiagnostics.BackgroundStateCancelled),
            AgentRunEventType.BackgroundActionCancelled,
            SecurityAuditAction.BackgroundActionCancelled,
            $"Background action {action.Id} ({action.ToolName}) was cancelled.",
            new { actionId = action.Id, toolName = action.ToolName, decidedBy = action.DecidedBy, reason = action.DecisionReason },
            action.DecidedBy,
            action.DecisionReason,
            cancellationToken).ConfigureAwait(false);
        await TellClosedAsync(action, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records that the action expired before a decision: counts it, appends the run event and writes the audit entry.
    /// </summary>
    public async Task ExpiredAsync(BackgroundAction action, CancellationToken cancellationToken = default)
    {
        await NotifyAsync(
            Counted(action, LariDiagnostics.BackgroundStateExpired, LariDiagnostics.ApprovalOutcomeExpired, action.FinishedAt ?? _clock.GetUtcNow()),
            AgentRunEventType.BackgroundActionExpired,
            SecurityAuditAction.BackgroundActionExpired,
            $"Background action {action.Id} ({action.ToolName}) expired without a decision.",
            new { actionId = action.Id, toolName = action.ToolName },
            null,
            null,
            cancellationToken).ConfigureAwait(false);
        await TellClosedAsync(action, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The start is a run event only: it is not a decision, so it needs no audit entry.</summary>
    public Task StartedAsync(BackgroundAction action, CancellationToken cancellationToken = default)
        => NotifyAsync(
            action,
            AgentRunEventType.BackgroundActionStarted,
            null,
            $"Background action {action.Id} ({action.ToolName}) started (attempt {action.Attempts}).",
            new { actionId = action.Id, toolName = action.ToolName, attempt = action.Attempts },
            null,
            null,
            cancellationToken);

    /// <summary>A running action reported progress: a run event only (no audit entry, no counter).</summary>
    public Task ProgressAsync(BackgroundAction action, CancellationToken cancellationToken = default)
        => NotifyAsync(
            action,
            AgentRunEventType.BackgroundActionProgress,
            null,
            $"Background action {action.Id} ({action.ToolName}) reported progress.",
            new { actionId = action.Id, toolName = action.ToolName, percent = action.ProgressPercent, message = action.ProgressMessage },
            null,
            null,
            cancellationToken);

    /// <summary>
    /// Records that the action ran and succeeded: counts it, appends the run event and writes the audit entry.
    /// </summary>
    public Task SucceededAsync(BackgroundAction action, CancellationToken cancellationToken = default)
        => NotifyAsync(
            Counted(action, LariDiagnostics.BackgroundStateSucceeded),
            AgentRunEventType.BackgroundActionSucceeded,
            SecurityAuditAction.BackgroundActionSucceeded,
            $"Background action {action.Id} ({action.ToolName}) succeeded.",
            new { actionId = action.Id, toolName = action.ToolName, attempts = action.Attempts, resultTruncated = action.ResultTruncated },
            action.DecidedBy,
            null,
            cancellationToken);

    /// <summary>
    /// Records that the action ran and failed: counts it, appends the run event and writes the audit entry.
    /// </summary>
    public Task FailedAsync(BackgroundAction action, CancellationToken cancellationToken = default)
        => NotifyAsync(
            Counted(action, LariDiagnostics.BackgroundStateFailed),
            AgentRunEventType.BackgroundActionFailed,
            SecurityAuditAction.BackgroundActionFailed,
            $"Background action {action.Id} ({action.ToolName}) failed: {action.Error}",
            new { actionId = action.Id, toolName = action.ToolName, attempts = action.Attempts, error = action.Error, errorCode = action.ErrorCode },
            action.DecidedBy,
            action.Error,
            cancellationToken);

    /// <summary>The request is audited here; the run's own <c>BackgroundActionRequested</c> event is published by the runtime inside its turn.</summary>
    public async Task AuditRequestedAsync(BackgroundAction action, CancellationToken cancellationToken = default)
    {
        await AuditAsync(
            Counted(action, LariDiagnostics.BackgroundStateRequested, approvalOutcome: action.RequiresApproval ? LariDiagnostics.ApprovalOutcomeRequested : null),
            SecurityAuditAction.BackgroundActionRequested,
            action.UserId,
            $"Background action {action.Id}: tool {action.ToolName} requested by agent {action.AgentName ?? action.AgentId.ToString("N")} in run {action.RunId:N}"
                + (action.RequiresApproval ? "; waiting for approval." : "; queued without approval."),
            cancellationToken).ConfigureAwait(false);
        if (action.Status == BackgroundActionStatus.PendingApproval)
        {
            await TellAsync(action, static (observer, told, token) => observer.OnRequestedAsync(told, token), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private Task TellClosedAsync(BackgroundAction action, CancellationToken cancellationToken)
        => action.RequiresApproval
            ? TellAsync(action, static (observer, told, token) => observer.OnClosedAsync(told, token), cancellationToken)
            : Task.CompletedTask;

    private async Task TellAsync(
        BackgroundAction action,
        Func<IBackgroundApprovalObserver, BackgroundAction, CancellationToken, ValueTask> tell,
        CancellationToken cancellationToken)
    {
        foreach (var observer in _approvalObservers)
        {
            try
            {
                await tell(observer, action, cancellationToken).ConfigureAwait(false);
            }
            // A provider's own timeout is a failure of the observer, not a cancellation of the caller.
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger?.LogWarning(exception, "An observer of background approvals failed for action {ActionId}.", action.Id);
            }
        }
    }

    /// <summary>
    /// Counts the state <paramref name="action"/> entered (and, for a decision on a pending action, the approval outcome with the time it
    /// waited) and returns it. Every state change goes through this notifier after the store accepted it, so each is counted once.
    /// </summary>
    private static BackgroundAction Counted(BackgroundAction action, string state, string? approvalOutcome = null, DateTimeOffset? decidedAt = null)
    {
        LariDiagnostics.RecordBackgroundAction(state);
        if (approvalOutcome is not null && action.RequiresApproval)
        {
            if (approvalOutcome == LariDiagnostics.ApprovalOutcomeRequested)
            {
                LariDiagnostics.RecordApprovalRequested();
            }
            else
            {
                LariDiagnostics.RecordApprovalDecision(approvalOutcome, decidedAt is { } at ? at - action.RequestedAt : null);
            }
        }

        return action;
    }

    private async Task NotifyAsync(
        BackgroundAction action,
        AgentRunEventType type,
        SecurityAuditAction? auditAction,
        string message,
        object data,
        string? actor,
        string? reason,
        CancellationToken cancellationToken)
    {
        try
        {
            await PublishAsync(action, type, message, data, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "Could not publish {EventType} for background action {ActionId}.", type, action.Id);
        }

        if (auditAction is { } auditKind)
        {
            var detail = $"Background action {action.Id}: tool {action.ToolName} {Verb(auditKind)}."
                + (string.IsNullOrWhiteSpace(reason) ? string.Empty : " Reason: " + Cap(reason));
            await AuditAsync(action, auditKind, actor, detail, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task AuditAsync(
        BackgroundAction action,
        SecurityAuditAction auditAction,
        string? actor,
        string detail,
        CancellationToken cancellationToken)
    {
        if (audit is null)
        {
            return;
        }

        try
        {
            await audit.RecordAsync(
                new SecurityAuditEntry(Guid.CreateVersion7(), action.TenantId, actor, action.Id, auditAction, detail, _clock.GetUtcNow()),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception, "Could not audit {Action} for background action {ActionId}.", auditAction, action.Id);
        }
    }

    private async Task PublishAsync(
        BackgroundAction action,
        AgentRunEventType type,
        string message,
        object data,
        CancellationToken cancellationToken)
    {
        // A call made inside a delegated child run is shown on the root run's stream, as the runtime projects the child's own events:
        // the event belongs to the root run and names the child as its source.
        var ownRunId = new AgentRunId(action.RunId);
        var rootId = new AgentRunId(action.RootRunId ?? action.RunId);
        var runId = rootId;

        // Events of a finished run still need a sequence above everything already stored for it, and the bus forgets a finished run after a
        // while (the in-memory bus after its retention, the Redis bus when the run stream expires), so the event history is consulted
        // too. The number itself comes from the run's allocator: the counter a live run draws its own from in this process, or the
        // shared allocator when the run executes in another one, so an event published while the run is still emitting cannot take a
        // number the run uses. The gate keeps this process's own notifier events in publish order.
        await _sequenceGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var last = await eventBus.GetLastSequenceAsync(runId, cancellationToken).ConfigureAwait(false);
            if (eventStore is not null)
            {
                last = Math.Max(last, await eventStore.GetLastSequenceAsync(runId, cancellationToken).ConfigureAwait(false));
            }

            var runEvent = new AgentRunEvent(type, message, _clock.GetUtcNow())
            {
                RunId = runId,
                RootRunId = rootId,
                SourceRunId = ownRunId == rootId ? null : ownRunId,
                AgentName = action.AgentName,
                TenantId = action.TenantId,
                SessionId = action.SessionId,
                Sequence = await _sequenceAllocator.NextAsync(runId, last, cancellationToken).ConfigureAwait(false),
                Data = data
            };
            await eventBus.PublishAsync(runEvent, cancellationToken).ConfigureAwait(false);
            if (eventStore is not null)
            {
                // The streaming observer appends the same event by id too; storing twice is harmless and keeps the history complete
                // for a host that has no observer.
                await eventStore.AppendAsync(runEvent, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _sequenceGate.Release();
        }
    }

    private static string Verb(SecurityAuditAction action)
        => action switch
        {
            SecurityAuditAction.BackgroundActionApproved => "approved",
            SecurityAuditAction.BackgroundActionRejected => "denied",
            SecurityAuditAction.BackgroundActionCancelled => "cancelled",
            SecurityAuditAction.BackgroundActionExpired => "expired",
            SecurityAuditAction.BackgroundActionSucceeded => "succeeded",
            SecurityAuditAction.BackgroundActionFailed => "failed",
            _ => "changed"
        };

    private static string Cap(string text)
    {
        text = text.Trim().ReplaceLineEndings(" ");
        return text.Length <= 500 ? text : text[..500];
    }
}
