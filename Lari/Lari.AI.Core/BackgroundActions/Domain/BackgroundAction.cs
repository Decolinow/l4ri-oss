using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.BackgroundActions.Domain;

/// <summary>
/// A tool call of an agent that runs outside the model turn. It is durable: the model gets <see cref="Id"/> back at once and the
/// action is decided, run and finished independently of the run that asked for it. The record is immutable; every change is a new
/// value written with a compare-and-set on <see cref="Version"/> (see <c>IBackgroundActionStore.TryUpdateAsync</c>), which is what
/// makes a claim exclusive and a decision final. Moves go through the methods below, which refuse an illegal one.
/// </summary>
/// <param name="Id">The action id the model gets back at once.</param>
/// <param name="TenantId">The owning tenant; every store call is scoped by it.</param>
/// <param name="UserId">The user the run acts for; this user, or an approver with the right permission, decides it.</param>
/// <param name="AgentId">The agent that asked for the tool call.</param>
/// <param name="RunId">The run that asked for it. The action outlives that run.</param>
/// <param name="ToolCallId">The id the model gave the tool call.</param>
/// <param name="ToolName">The tool to run.</param>
/// <param name="Risk">The risk class of the tool, which drives whether approval is needed.</param>
/// <param name="Status">The current state; moves only through the methods of this record.</param>
/// <param name="RequestedAt">When the action was recorded (UTC).</param>
/// <param name="ExpiresAt">When a pending action stops waiting for a decision and becomes expired.</param>
/// <param name="IdempotencyKey">Derived from tenant, run and tool call id, so recording the same call again returns the same action.</param>
public sealed record BackgroundAction(
    string Id,
    string TenantId,
    string UserId,
    Guid AgentId,
    Guid RunId,
    string ToolCallId,
    string ToolName,
    ToolRisk Risk,
    BackgroundActionStatus Status,
    DateTimeOffset RequestedAt,
    DateTimeOffset ExpiresAt,
    string IdempotencyKey)
{
    /// <summary>The agent name when the action was recorded, kept so the label survives a deleted agent.</summary>
    public string? AgentName { get; init; }


    /// <summary>The top-level run of the delegation tree <see cref="RunId"/> belongs to; null for a top-level run.</summary>
    public Guid? RootRunId { get; init; }

    /// <summary>The permission ceiling of the run, applied when the action executes; null when none.</summary>
    public IReadOnlyList<string>? PermissionCeiling { get; init; }

    /// <summary>The chat session of the run, when it had one.</summary>
    public string? SessionId { get; init; }

    /// <summary>The user-facing label of the tool, with the placeholders already filled in.</summary>
    public string? Annotation { get; init; }

    /// <summary>True when the action waited (or waits) for a decision; false when the tool needed none and it was queued at once.</summary>
    public bool RequiresApproval { get; init; }

    /// <summary>A short <c>name=value</c> summary of the arguments with sensitive values masked and long ones cut. Safe to show.</summary>
    public string ArgumentsSummary { get; init; } = string.Empty;

    /// <summary>The full arguments JSON, protected with the secret encryption service (see <see cref="ArgumentsIv"/>). Cleared when the action ends.</summary>
    public string? ProtectedArguments { get; init; }

    /// <summary>The initialisation vector of <see cref="ProtectedArguments"/>; null means the value is not encrypted (no encryption service in the host).</summary>
    public string? ArgumentsIv { get; init; }

    /// <summary>The user that approved, rejected or cancelled the action.</summary>
    public string? DecidedBy { get; init; }

    /// <summary>Display name of <see cref="UserId"/> when the action was recorded; filled by the first-party stores, cleared by erasure.</summary>
    public string? UserName { get; init; }

    /// <summary>Display name of <see cref="DecidedBy"/> when the decision was stored; filled by the first-party stores, cleared by erasure.</summary>
    public string? DecidedByName { get; init; }

    /// <summary>When the decision was taken.</summary>
    public DateTimeOffset? DecidedAt { get; init; }

    /// <summary>The reason given with the decision, with control characters removed; for an expired action, a fixed text.</summary>
    public string? DecisionReason { get; init; }

    /// <summary>When an executor first claimed the action; kept across retries.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>When the action reached a terminal state.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>How many times an executor claimed the action. At-most-once execution means this stays 1 unless the tool is retry-safe.</summary>
    public int Attempts { get; init; }

    /// <summary>The tool's result, redacted and cut to the size cap.</summary>
    public string? Result { get; init; }

    /// <summary>True when the stored <see cref="Result"/> is cut; the full output is behind <see cref="ResultReference"/>.</summary>
    public bool ResultTruncated { get; init; }

    /// <summary>A pointer to the full result in tool-output storage when it did not fit <see cref="Result"/>.</summary>
    public string? ResultReference { get; init; }

    /// <summary>How far a running action says it is, 0 to 100, when its tool reported it (<see cref="BackgroundActionProgress"/>); null when it did not.</summary>
    public int? ProgressPercent { get; init; }

    /// <summary>The step a running action says it is on (redacted, at most <see cref="BackgroundActionProgress.MaxMessageLength"/> characters); null when none was reported.</summary>
    public string? ProgressMessage { get; init; }

    /// <summary>When the last progress was stored.</summary>
    public DateTimeOffset? ProgressAt { get; init; }

    /// <summary>The failure text of a failed or interrupted attempt, redacted.</summary>
    public string? Error { get; init; }

    /// <summary>A short machine code for the failure.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>The earliest time an <see cref="BackgroundActionStatus.Approved"/> action may be claimed (set for a retry); null means now.</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>The executor that holds the claim on a running action.</summary>
    public string? LeaseOwner { get; init; }

    /// <summary>When the claim lapses if the executor does not renew it; a lapsed lease lets another executor take the action over.</summary>
    public DateTimeOffset? LeaseExpiresAt { get; init; }

    /// <summary>Grows with every claim. A write made under an older token (a replaced executor) is refused.</summary>
    public long FencingToken { get; init; }

    /// <summary>When someone asked to cancel the action while it was running; null when nobody did.</summary>
    public DateTimeOffset? CancelRequestedAt { get; init; }

    /// <summary>Who asked to cancel the running action.</summary>
    public string? CancelRequestedBy { get; init; }

    /// <summary>The reason given with the request to cancel.</summary>
    public string? CancelReason { get; init; }

    /// <summary>When the finished action is deleted by the cleanup sweep; null while it is not finished.</summary>
    public DateTimeOffset? RetainUntil { get; init; }

    /// <summary>Optimistic concurrency token. A store sets 1 on create and adds 1 on every accepted update.</summary>
    public long Version { get; init; }

    /// <summary>True for the states that cannot change any more: succeeded, failed, rejected, cancelled and expired.</summary>
    public bool IsTerminal => BackgroundActionTransitions.IsTerminal(Status);

    private BackgroundAction MoveTo(BackgroundActionStatus to)
    {
        if (!BackgroundActionTransitions.CanTransition(Status, to))
        {
            throw new InvalidBackgroundActionTransitionException(Id, Status, to);
        }

        return this with { Status = to };
    }

    // The arguments are only needed to run the call; once the action cannot run again they are dropped.
    private BackgroundAction Finish(DateTimeOffset now, TimeSpan retention)
        => this with
        {
            FinishedAt = now,
            RetainUntil = now + retention,
            ProtectedArguments = null,
            ArgumentsIv = null,
            LeaseOwner = null,
            LeaseExpiresAt = null,
            NextAttemptAt = null
        };

    // Pending to Approved and Running to Approved are both legal moves of the machine, but they are different acts: a decision and a retry.
    private void Require(BackgroundActionStatus expected, BackgroundActionStatus to)
    {
        if (Status != expected)
        {
            throw new InvalidBackgroundActionTransitionException(Id, Status, to);
        }
    }

    /// <summary>Records the approval: pending to approved. Throws <see cref="InvalidBackgroundActionTransitionException"/> from any other state.</summary>
    public BackgroundAction Approve(string? decidedBy, string? reason, DateTimeOffset now)
    {
        Require(BackgroundActionStatus.PendingApproval, BackgroundActionStatus.Approved);
        return MoveTo(BackgroundActionStatus.Approved) with { DecidedBy = decidedBy, DecidedByName = null, DecidedAt = now, DecisionReason = SensitiveText.StripControlCharacters(reason) };
    }

    /// <summary>A human denies the action: pending to rejected, terminal, arguments dropped. The tool never runs.</summary>
    public BackgroundAction Reject(string? decidedBy, string? reason, DateTimeOffset now, TimeSpan retention)
        => MoveTo(BackgroundActionStatus.Rejected).Finish(now, retention) with { DecidedBy = decidedBy, DecidedByName = null, DecidedAt = now, DecisionReason = SensitiveText.StripControlCharacters(reason) };

    /// <summary>Asks the executor to stop a running action; the action stays running until the executor ends it.</summary>
    public BackgroundAction RequestCancellation(string? requestedBy, string? reason, DateTimeOffset now)
        => Status == BackgroundActionStatus.Running
            ? this with { CancelRequestedAt = now, CancelRequestedBy = requestedBy, CancelReason = SensitiveText.StripControlCharacters(reason) }
            : throw new InvalidBackgroundActionTransitionException(Id, Status, BackgroundActionStatus.Cancelled);

    /// <summary>Cancels an action that has not started, or ends a running one that was stopped: terminal, arguments dropped. Throws when the transition is not legal from the current state.</summary>
    public BackgroundAction Cancel(string? decidedBy, string? reason, DateTimeOffset now, TimeSpan retention)
        => MoveTo(BackgroundActionStatus.Cancelled).Finish(now, retention) with { DecidedBy = decidedBy, DecidedByName = null, DecidedAt = now, DecisionReason = SensitiveText.StripControlCharacters(reason) };

    /// <summary>A pending action reaches its expiry without a decision: terminal, arguments dropped.</summary>
    public BackgroundAction Expire(DateTimeOffset now, TimeSpan retention)
        => MoveTo(BackgroundActionStatus.Expired).Finish(now, retention) with { DecisionReason = "No decision before the pending expiry." };

    /// <summary>An executor takes the action: Approved to Running with a lease, one more attempt and a higher fencing token.</summary>
    public BackgroundAction Claim(string owner, TimeSpan lease, DateTimeOffset now)
        => MoveTo(BackgroundActionStatus.Running) with
        {
            LeaseOwner = owner,
            LeaseExpiresAt = now + lease,
            StartedAt = StartedAt ?? now,
            Attempts = Attempts + 1,
            FencingToken = FencingToken + 1,
            NextAttemptAt = null
        };

    /// <summary>The lease of a running action, pushed out while the executor is alive.</summary>
    public BackgroundAction RenewLease(DateTimeOffset until)
        => Status == BackgroundActionStatus.Running
            ? this with { LeaseExpiresAt = until }
            : throw new InvalidBackgroundActionTransitionException(Id, Status, BackgroundActionStatus.Running);

    /// <summary>
    /// Stores the progress a running tool reported: the percent clamped to 0..100 and the message without control characters (already
    /// redacted by the caller) and cut to <see cref="BackgroundActionProgress.MaxMessageLength"/>. A report with no percent keeps the last
    /// one; a report with no message keeps the last message. Throws <see cref="InvalidBackgroundActionTransitionException"/> unless the action is running.
    /// </summary>
    public BackgroundAction ReportProgress(int? percent, string? message, DateTimeOffset now)
    {
        if (Status != BackgroundActionStatus.Running)
        {
            throw new InvalidBackgroundActionTransitionException(Id, Status, BackgroundActionStatus.Running);
        }

        var text = SensitiveText.StripControlCharacters(message)?.Trim();
        if (text is { Length: > BackgroundActionProgress.MaxMessageLength })
        {
            text = text[..BackgroundActionProgress.MaxMessageLength];
        }

        return this with
        {
            ProgressPercent = percent is { } value ? Math.Clamp(value, 0, 100) : ProgressPercent,
            ProgressMessage = string.IsNullOrEmpty(text) ? ProgressMessage : text,
            ProgressAt = now
        };
    }

    /// <summary>The tool finished: running to succeeded, terminal. The result is stored without control characters; the arguments are dropped.</summary>
    public BackgroundAction Succeed(string? result, bool truncated, string? resultReference, DateTimeOffset now, TimeSpan retention)
        => MoveTo(BackgroundActionStatus.Succeeded).Finish(now, retention) with
        {
            Result = SensitiveText.StripControlCharacters(result),
            ResultTruncated = truncated,
            ResultReference = resultReference,
            Error = null,
            ErrorCode = null
        };

    /// <summary>The tool failed for good: terminal, with the error, its code and an optional partial result; the arguments are dropped.</summary>
    public BackgroundAction Fail(string error, string? errorCode, DateTimeOffset now, TimeSpan retention, string? result = null)
        => MoveTo(BackgroundActionStatus.Failed).Finish(now, retention) with { Error = SensitiveText.StripControlCharacters(error), ErrorCode = errorCode, Result = SensitiveText.StripControlCharacters(result) };

    /// <summary>A retry-safe action whose attempt failed or was interrupted goes back to the queue, not before <paramref name="notBefore"/>.</summary>
    public BackgroundAction Requeue(string error, string? errorCode, DateTimeOffset notBefore)
    {
        Require(BackgroundActionStatus.Running, BackgroundActionStatus.Approved);
        return MoveTo(BackgroundActionStatus.Approved) with
        {
            Error = SensitiveText.StripControlCharacters(error),
            ErrorCode = errorCode,
            NextAttemptAt = notBefore,
            LeaseOwner = null,
            LeaseExpiresAt = null
        };
    }
}
