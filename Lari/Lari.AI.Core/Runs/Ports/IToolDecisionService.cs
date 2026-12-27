using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// One decision about the tool call a run is paused on. The caller has already authenticated the person and checked that they can
/// reach <paramref name="Run"/>.
/// </summary>
/// <param name="Run">The run the person acted on; a root run reaches the pending call of a delegated child.</param>
/// <param name="ToolCallId">The pending call.</param>
/// <param name="TenantId">Tenant of the run.</param>
/// <param name="DecidedBy">The user who decides.</param>
/// <param name="Approve">True to approve, false to reject.</param>
public sealed record ToolDecision(AgentRun Run, string ToolCallId, string TenantId, string? DecidedBy, bool Approve)
{
    /// <summary>Reason of a rejection.</summary>
    public string? Reason { get; init; }
    /// <summary>Statements made with an approval.</summary>
    public IReadOnlyDictionary<string, string>? Values { get; init; }
    /// <summary>Whether the person holds the privileged tools permission.</summary>
    public bool MayApprovePrivileged { get; init; }
    /// <summary>
    /// The authenticator code of a requester approving their own privileged call because nobody else could. Only a screen where the
    /// person types it may set it; <see cref="Reason"/> must say why.
    /// </summary>
    public string? SoleApproverCode { get; init; }
    /// <summary>Keeps <see cref="Reason"/> of an approval in the audit entry.</summary>
    public bool AuditReason { get; init; }
    /// <summary>The permissions of a narrowed access token; null for an unrestricted caller.</summary>
    public IReadOnlyList<string>? PermissionCeiling { get; init; }
    /// <summary>How the decision arrived when it was not the console, for the audit entry. Never message text.</summary>
    public string? Via { get; init; }
    /// <summary>How the answer arrived. An approval that came from audio is refused.</summary>
    public InputOrigin InputOrigin { get; init; } = InputOrigin.Typed;
}

/// <summary>How a decision ended.</summary>
public enum ToolDecisionStatus
{
    /// <summary>Recorded, audited, published, and the run resumed.</summary>
    Ok,
    /// <summary>A privileged call and no permission.</summary>
    Forbidden,
    /// <summary>The run is not in a state that takes this decision.</summary>
    Conflict,
    /// <summary>The runtime rejected the input.</summary>
    Invalid,
    /// <summary>The statements the tool asks for are missing or invalid.</summary>
    AttestationRequired
}

/// <summary>The outcome of a decision; <paramref name="Error"/> is what the runtime threw, when it did.</summary>
public sealed record ToolDecisionResult(ToolDecisionStatus Status, string? Message = null, Exception? Error = null);

/// <summary>Takes a tool approval decision the same way whatever it arrived by (console or channel).</summary>
public interface IToolDecisionService
{
    /// <summary>Records the decision, audits it, publishes it and resumes the run.</summary>
    ValueTask<ToolDecisionResult> DecideAsync(ToolDecision decision, CancellationToken cancellationToken = default);
}

/// <summary>Told after a decision was recorded.</summary>
public interface IToolDecisionObserver
{
    /// <summary>A call of <paramref name="runId"/> was decided.</summary>
    ValueTask OnDecidedAsync(string tenantId, AgentRunId runId, string toolCallId, CancellationToken cancellationToken = default);
}

/// <summary>Starts the continuation of a decided run in the background.</summary>
public interface IDecidedRunResumer
{
    /// <summary>Resumes the run; returns at once.</summary>
    void Resume(AgentRunId runId, string tenantId);
}
