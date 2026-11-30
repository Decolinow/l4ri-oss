using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Agents.Domain;

/// <summary>
/// Typed result of a child run spawned via agent-to-agent delegation: what the parent's model context is fed back after the child run
/// concludes, distinct from a regular tool result.
/// </summary>
public sealed record DelegationOutcome(
    AgentId TargetAgentId,
    AgentRunId ChildRunId,
    AgentRunState Status,
    string Answer)
{
    /// <summary>
    /// True when the child is paused for a tool approval. The parent pauses on the child as well
    /// and resumes with the child's result once the child finishes. The child is resumed or
    /// cancelled on its own run.
    /// </summary>
    public bool IsPending => Status is AgentRunState.WaitingForApproval;

    /// <summary>
    /// True when the child run did not complete, that is, any state other than <see cref="AgentRunState.Completed"/> (including a pending approval).
    /// </summary>
    public bool IsError => Status is not AgentRunState.Completed;
}
