namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// How many runs of the whole installation (every tenant) are not finished, by state, and how many wait for a tool-call decision.
/// Feeds the <c>lari.runs.active</c> and <c>lari.approval.pending</c> gauges; carries no tenant, user or run.
/// </summary>
/// <param name="Created">Runs in state <see cref="AgentRunState.Created"/>.</param>
/// <param name="Queued">Runs in state <see cref="AgentRunState.Queued"/>.</param>
/// <param name="Running">Runs in state <see cref="AgentRunState.Running"/>.</param>
/// <param name="WaitingForApproval">Runs in state <see cref="AgentRunState.WaitingForApproval"/>.</param>
/// <param name="PendingApprovals">The runs of the approvals inbox filter: waiting, a call is waiting and it is not decided yet.</param>
public sealed record RunActivityCounts(long Created, long Queued, long Running, long WaitingForApproval, long PendingApprovals)
{
    /// <summary>Runs in state <see cref="AgentRunState.WaitingForInput"/>.</summary>
    public long WaitingForInput { get; init; }
}
