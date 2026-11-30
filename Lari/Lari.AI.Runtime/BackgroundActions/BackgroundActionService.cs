using System.Text.Json;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.BackgroundActions.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Runtime.BackgroundActions;

/// <summary>What a runtime asks for when the model calls a background tool.</summary>
public sealed record BackgroundActionRequest(
    string TenantId,
    string UserId,
    Guid AgentId,
    string? AgentName,
    Guid RunId,
    Guid? RootRunId,
    string? SessionId,
    string ToolCallId,
    string ToolName,
    string ArgumentsJson,
    ToolDescriptor Descriptor,
    string? Annotation);

/// <summary>A request that was refused before anything was recorded; the message is safe to give to the model.</summary>
public sealed class BackgroundActionRefusedException(string message) : InvalidOperationException(message);

/// <summary>The outcome of a decision on a background action.</summary>
public enum BackgroundActionDecisionOutcome
{
    /// <summary>The decision was recorded.</summary>
    Ok,
    /// <summary>The tenant has no such action.</summary>
    NotFound,
    /// <summary>The action is not in a state that allows the decision.</summary>
    Conflict
}

/// <summary>
/// The result of a decision.
/// </summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Action">The action after the decision; <c>null</c> when it was not found.</param>
/// <param name="Message">Why the decision was refused; <c>null</c> when it was recorded.</param>
public sealed record BackgroundActionDecisionResult(BackgroundActionDecisionOutcome Outcome, BackgroundAction? Action, string? Message)
{
    /// <summary>Whether the decision was recorded.</summary>
    public bool IsOk => Outcome == BackgroundActionDecisionOutcome.Ok;
}

/// <summary>
/// The use cases of background actions that are not the execution itself: recording a request, deciding it, reading it. Callers
/// check who may do what (tenant, owner, privilege); this class enforces the state machine and keeps the audit and event trail.
/// </summary>
public interface IBackgroundActionService
{
    /// <summary>
    /// Records the call, or returns the action already recorded for the same tenant, run and tool call id (a replayed model round must
    /// not create a second action). A tool that needs no approval is queued at once.
    /// </summary>
    Task<(BackgroundAction Action, bool Created)> RequestAsync(BackgroundActionRequest request, CancellationToken cancellationToken = default);

    /// <summary>Approves a pending action; <paramref name="decidedBy"/> is who decided.</summary>
    Task<BackgroundActionDecisionResult> ApproveAsync(string tenantId, string actionId, string decidedBy, CancellationToken cancellationToken = default);

    /// <summary>Denies a pending action. A reason is required.</summary>
    Task<BackgroundActionDecisionResult> RejectAsync(string tenantId, string actionId, string decidedBy, string reason, CancellationToken cancellationToken = default);

    /// <summary>Withdraws a pending or approved-but-not-started action.</summary>
    Task<BackgroundActionDecisionResult> CancelAsync(string tenantId, string actionId, string decidedBy, string? reason, CancellationToken cancellationToken = default);

    /// <summary>Returns the action, or <c>null</c> when the tenant has none with that id.</summary>
    Task<BackgroundAction?> GetAsync(string tenantId, string actionId, CancellationToken cancellationToken = default);

    /// <summary>Lists the actions that match the query.</summary>
    Task<IReadOnlyList<BackgroundAction>> ListAsync(BackgroundActionQuery query, CancellationToken cancellationToken = default);

    /// <summary>The text a model receives at once for a recorded action.</summary>
    string BuildModelReply(BackgroundAction action);
}

/// <summary>
/// The default service. A secret encryption service, when given, protects the stored arguments.
/// </summary>
public sealed class BackgroundActionService(
    IBackgroundActionStore store,
    BackgroundActionNotifier notifier,
    BackgroundActionOptions options,
    ISecretEncryptionService? encryption = null,
    TimeProvider? clock = null) : IBackgroundActionService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The longest reason a deny, cancel or inline reject may carry (it is stored, audited and shown to the model).</summary>
    public const int MaxDecisionReasonLength = 500;

    /// <summary>Throws <see cref="ArgumentException"/> when a decision reason is longer than <see cref="MaxDecisionReasonLength"/>.</summary>
    public static void EnsureReasonLength(string? reason)
    {
        if (reason is not null && reason.Length > MaxDecisionReasonLength)
        {
            throw new ArgumentException($"The reason must be at most {MaxDecisionReasonLength} characters.", nameof(reason));
        }
    }

    /// <summary>The message of a refused approval of a privileged action by the user who requested it.</summary>
    public const string RequesterMayNotApprovePrivileged = "The action is privileged and cannot be approved by the user who requested it.";

    /// <inheritdoc />
    public async Task<(BackgroundAction Action, bool Created)> RequestAsync(
        BackgroundActionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = _clock.GetUtcNow();
        var requiresApproval = request.Descriptor.EffectiveRequiresApproval;

        var (protectedArguments, iv) = Protect(request.ArgumentsJson);
        var action = new BackgroundAction(
            BackgroundActionId.New(),
            request.TenantId,
            request.UserId,
            request.AgentId,
            request.RunId,
            request.ToolCallId,
            request.ToolName,
            request.Descriptor.Risk,
            requiresApproval ? BackgroundActionStatus.PendingApproval : BackgroundActionStatus.Approved,
            now,
            now + options.PendingExpiry,
            IdempotencyKeyFor(request.TenantId, request.RunId, request.ToolCallId))
        {
            AgentName = request.AgentName,
            RootRunId = request.RootRunId,
            SessionId = request.SessionId,
            Annotation = request.Annotation,
            RequiresApproval = requiresApproval,
            ArgumentsSummary = SensitiveText.SummarizeArguments(request.ArgumentsJson) ?? string.Empty,
            ProtectedArguments = protectedArguments,
            ArgumentsIv = iv,
            // A tool that needs no approval is cleared by the system itself; the record says so instead of leaving the decision blank.
            DecidedBy = requiresApproval ? null : "system",
            DecidedAt = requiresApproval ? null : now,
            DecisionReason = requiresApproval ? null : "The tool does not require approval."
        };

        // The bounds on what is queued or running (per user and per tenant) and on what one user can pile up waiting for a decision
        // keep a looping model from filling the queue or flooding the approvals inbox. They are checked inside the store, atomically
        // with the insert, so two replicas cannot both pass the check.
        var admission = await store.CreateWithinLimitsAsync(
            action,
            new BackgroundActionLimits(
                [BackgroundActionStatus.Approved, BackgroundActionStatus.Running],
                options.MaxActivePerUser,
                options.MaxActivePerTenant,
                requiresApproval ? options.MaxPendingPerUser : null),
            cancellationToken).ConfigureAwait(false);
        switch (admission.Refused)
        {
            case BackgroundActionLimit.ActivePerUser:
                throw new BackgroundActionRefusedException(
                    $"Too many background actions of this user are already queued or running ({options.MaxActivePerUser}); '{request.ToolName}' was not requested. Tell the user and wait for some to finish.");
            case BackgroundActionLimit.ActivePerTenant:
                throw new BackgroundActionRefusedException(
                    $"Too many background actions of this tenant are already queued or running ({options.MaxActivePerTenant}); '{request.ToolName}' was not requested. Try again later.");
            case BackgroundActionLimit.PendingPerUser:
                throw new BackgroundActionRefusedException(
                    $"Too many background actions are already waiting for approval ({options.MaxPendingPerUser}); '{request.ToolName}' was not requested. Tell the user and wait for the pending ones to be decided.");
        }

        var (stored, created) = (admission.Action, admission.Created);
        if (created)
        {
            await notifier.AuditRequestedAsync(stored, cancellationToken).ConfigureAwait(false);
        }

        return (stored, created);
    }

    /// <inheritdoc />
    public async Task<BackgroundActionDecisionResult> ApproveAsync(
        string tenantId, string actionId, string decidedBy, CancellationToken cancellationToken = default)
    {
        var action = await LoadRawAsync(tenantId, actionId, cancellationToken).ConfigureAwait(false);
        if (action is null)
        {
            return NotFound();
        }

        var now = _clock.GetUtcNow();
        if (await ExpireIfDueAsync(action, now, cancellationToken).ConfigureAwait(false) is { } expired)
        {
            return expired;
        }

        if (action.Status != BackgroundActionStatus.PendingApproval)
        {
            return Conflict(action, $"The action is {action.Status}; only a pending action can be approved.");
        }

        // The requester-versus-approver rule of inline approvals: nobody approves a privileged call they asked for themselves.
        if (action.Risk == ToolRisk.Privileged && string.Equals(decidedBy, action.UserId, StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(action, RequesterMayNotApprovePrivileged);
        }

        var stored = await store.TryUpdateAsync(action.Approve(decidedBy, null, now), action.Version, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return await ConflictAfterRaceAsync(tenantId, actionId, cancellationToken).ConfigureAwait(false);
        }

        await notifier.ApprovedAsync(stored, cancellationToken).ConfigureAwait(false);
        return new BackgroundActionDecisionResult(BackgroundActionDecisionOutcome.Ok, stored, null);
    }

    /// <inheritdoc />
    public async Task<BackgroundActionDecisionResult> RejectAsync(
        string tenantId, string actionId, string decidedBy, string reason, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("A reason is required to deny a background action.", nameof(reason));
        }

        EnsureReasonLength(reason);

        var action = await LoadRawAsync(tenantId, actionId, cancellationToken).ConfigureAwait(false);
        if (action is null)
        {
            return NotFound();
        }

        if (await ExpireIfDueAsync(action, _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false) is { } expired)
        {
            return expired;
        }

        if (action.Status != BackgroundActionStatus.PendingApproval)
        {
            return Conflict(action, $"The action is {action.Status}; only a pending action can be denied.");
        }

        var stored = await store.TryUpdateAsync(
            action.Reject(decidedBy, reason.Trim(), _clock.GetUtcNow(), options.ResultRetention), action.Version, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return await ConflictAfterRaceAsync(tenantId, actionId, cancellationToken).ConfigureAwait(false);
        }

        await notifier.RejectedAsync(stored, cancellationToken).ConfigureAwait(false);
        return new BackgroundActionDecisionResult(BackgroundActionDecisionOutcome.Ok, stored, null);
    }

    /// <inheritdoc />
    public async Task<BackgroundActionDecisionResult> CancelAsync(
        string tenantId, string actionId, string decidedBy, string? reason, CancellationToken cancellationToken = default)
    {
        EnsureReasonLength(reason);
        var action = await LoadRawAsync(tenantId, actionId, cancellationToken).ConfigureAwait(false);
        if (action is null)
        {
            return NotFound();
        }

        if (await ExpireIfDueAsync(action, _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false) is { } expired)
        {
            return expired;
        }

        if (action.Status is not (BackgroundActionStatus.PendingApproval or BackgroundActionStatus.Approved))
        {
            return Conflict(action, $"The action is {action.Status}; only a pending or approved action that has not started can be cancelled.");
        }

        var stored = await store.TryUpdateAsync(
            action.Cancel(decidedBy, string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(), _clock.GetUtcNow(), options.ResultRetention),
            action.Version,
            cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            // The executor may have claimed it between the read and the write: say so instead of pretending it was withdrawn.
            return await ConflictAfterRaceAsync(tenantId, actionId, cancellationToken).ConfigureAwait(false);
        }

        await notifier.CancelledAsync(stored, cancellationToken).ConfigureAwait(false);
        return new BackgroundActionDecisionResult(BackgroundActionDecisionOutcome.Ok, stored, null);
    }

    /// <inheritdoc />
    public async Task<BackgroundAction?> GetAsync(string tenantId, string actionId, CancellationToken cancellationToken = default)
        => await LoadAsync(tenantId, actionId, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<BackgroundAction>> ListAsync(BackgroundActionQuery query, CancellationToken cancellationToken = default)
    {
        var page = await store.ListAsync(query, cancellationToken).ConfigureAwait(false);
        // A pending action past its expiry reads as Expired even before the sweep reaches it, so no screen offers a decision that would fail.
        var now = _clock.GetUtcNow();
        return page.Select(action => ReadAsOfNow(action, now)).ToList();
    }

    /// <inheritdoc />
    public string BuildModelReply(BackgroundAction action)
    {
        var message = action.Status switch
        {
            BackgroundActionStatus.PendingApproval =>
                "The action was recorded and is waiting for a person to approve it. It has not run. The result will not be added to this conversation; "
                + "call get_background_action with this actionId later to see its status and result. Tell the user that approval is needed.",
            BackgroundActionStatus.Approved =>
                "The action was queued and will run in the background. The result will not be added to this conversation; "
                + "call get_background_action with this actionId later to see its status and result.",
            _ => $"The action is {action.Status}."
        };
        return JsonSerializer.Serialize(new { actionId = action.Id, status = action.Status.ToString(), message });
    }

    private async Task<BackgroundAction?> LoadAsync(string tenantId, string actionId, CancellationToken cancellationToken)
    {
        if (!BackgroundActionId.IsWellFormed(actionId))
        {
            return null;
        }

        var action = await store.GetAsync(tenantId, actionId, cancellationToken).ConfigureAwait(false);
        return action is null ? null : ReadAsOfNow(action, _clock.GetUtcNow());
    }

    private async Task<BackgroundAction?> LoadRawAsync(string tenantId, string actionId, CancellationToken cancellationToken)
        => BackgroundActionId.IsWellFormed(actionId)
            ? await store.GetAsync(tenantId, actionId, cancellationToken).ConfigureAwait(false)
            : null;

    // A pending action past its expiry is expired on the spot, so a decision never lands on it.
    private async Task<BackgroundActionDecisionResult?> ExpireIfDueAsync(BackgroundAction action, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (action.Status != BackgroundActionStatus.PendingApproval || action.ExpiresAt > now)
        {
            return null;
        }

        await ExpireAsync(action, cancellationToken).ConfigureAwait(false);
        return Conflict(action with { Status = BackgroundActionStatus.Expired }, "The action expired before it was decided.");
    }

    private BackgroundAction ReadAsOfNow(BackgroundAction action, DateTimeOffset now)
        => action.Status == BackgroundActionStatus.PendingApproval && action.ExpiresAt <= now
            ? action with { Status = BackgroundActionStatus.Expired, DecisionReason = "No decision before the pending expiry.", FinishedAt = action.ExpiresAt }
            : action;

    private async Task ExpireAsync(BackgroundAction action, CancellationToken cancellationToken)
    {
        var stored = await store.TryUpdateAsync(action.Expire(_clock.GetUtcNow(), options.ResultRetention), action.Version, cancellationToken).ConfigureAwait(false);
        if (stored is not null)
        {
            await notifier.ExpiredAsync(stored, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<BackgroundActionDecisionResult> ConflictAfterRaceAsync(string tenantId, string actionId, CancellationToken cancellationToken)
    {
        var current = await store.GetAsync(tenantId, actionId, cancellationToken).ConfigureAwait(false);
        return current is null
            ? NotFound()
            : Conflict(current, $"The action changed while it was being decided and is now {current.Status}.");
    }

    private static BackgroundActionDecisionResult NotFound() => new(BackgroundActionDecisionOutcome.NotFound, null, null);

    private static BackgroundActionDecisionResult Conflict(BackgroundAction action, string message)
        => new(BackgroundActionDecisionOutcome.Conflict, action, message);

    private (string? Value, string? Iv) Protect(string argumentsJson)
    {
        if (encryption is null)
        {
            return (argumentsJson, null);
        }

        var (cipher, iv) = encryption.Encrypt(argumentsJson);
        return (cipher, iv);
    }

    /// <summary>The key a tool call is recorded under: one action per tenant, run and tool call id.</summary>
    public static string IdempotencyKeyFor(string tenantId, Guid runId, string toolCallId)
        => $"{tenantId}|{runId:N}|{toolCallId}";

    /// <summary>The arguments JSON of an action, decrypted; <c>null</c> when they were dropped (the action ended) or cannot be read.</summary>
    public static string? Unprotect(BackgroundAction action, ISecretEncryptionService? encryption)
    {
        if (action.ProtectedArguments is null)
        {
            return null;
        }

        if (action.ArgumentsIv is null)
        {
            return action.ProtectedArguments;
        }

        try
        {
            return encryption?.Decrypt(action.ProtectedArguments, action.ArgumentsIv);
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or FormatException)
        {
            return null;
        }
    }
}
