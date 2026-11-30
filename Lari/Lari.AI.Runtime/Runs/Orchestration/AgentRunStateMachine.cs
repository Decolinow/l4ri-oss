using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Runtime.Runs.Orchestration;

/// <summary>
/// Orchestration-facing entry point for the run lifecycle rules. The rules themselves live in
/// <see cref="AgentRunTransitions"/> so that durable stores in Persistence projects can enforce
/// the same table without depending on Runtime.
/// </summary>
public static class AgentRunStateMachine
{
    /// <summary>Whether a run in state <paramref name="current"/> may move to <paramref name="next"/>.</summary>
    public static bool CanTransition(AgentRunState current, AgentRunState next)
        => AgentRunTransitions.CanTransition(current, next);
}
