namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// The legal lifecycle transitions of an <see cref="AgentRun"/>. This is the single source of
/// truth shared by every <see cref="Ports.IRunStore"/> implementation, so in-memory and durable
/// stores enforce the same rules. Terminal states never transition again.
/// </summary>
public static class AgentRunTransitions
{
    /// <summary>Whether the state is final: Completed, Failed, Cancelled or TimedOut.</summary>
    public static bool IsTerminal(AgentRunState state)
        => state is AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled or AgentRunState.TimedOut or AgentRunState.Capped;

    /// <summary>Whether the run is paused on a person: WaitingForApproval or WaitingForInput.</summary>
    public static bool IsPaused(AgentRunState state)
        => state is AgentRunState.WaitingForApproval or AgentRunState.WaitingForInput;

    /// <summary>
    /// Whether a run in <paramref name="current"/> may move to <paramref name="next"/>. A terminal state never changes.
    /// </summary>
    public static bool CanTransition(AgentRunState current, AgentRunState next)
    {
        if (IsTerminal(current))
        {
            return false;
        }

        return (current, next) switch
        {
            (AgentRunState.Created, AgentRunState.Queued) => true,
            // A run can fail before it is ever queued, for example when its request is rejected during
            // validation or setup. It has no execution to end, so it goes straight to Failed.
            (AgentRunState.Created, AgentRunState.Failed) => true,
            (AgentRunState.Queued, AgentRunState.Running) => true,
            // A run that is queued can still fail or be cancelled before it starts, for example when a write between
            // Queued and Running throws. Completing it is not allowed: a run that never ran has no result.
            (AgentRunState.Queued, AgentRunState.Failed) => true,
            (AgentRunState.Queued, AgentRunState.Cancelled) => true,
            // A run can be cancelled before it is queued, for the same reason it can fail then.
            (AgentRunState.Created, AgentRunState.Cancelled) => true,
            (AgentRunState.Running, AgentRunState.WaitingForApproval) => true,
            (AgentRunState.WaitingForApproval, AgentRunState.Running) => true,
            (AgentRunState.Running, AgentRunState.Completed) => true,
            (AgentRunState.Running, AgentRunState.Failed) => true,
            (AgentRunState.Running, AgentRunState.Cancelled) => true,
            (AgentRunState.Running, AgentRunState.TimedOut) => true,
            (AgentRunState.Running, AgentRunState.Capped) => true,
            // A run waiting for a decision can still end: cancelled by the user, failed or timed out.
            (AgentRunState.WaitingForApproval, AgentRunState.Cancelled) => true,
            (AgentRunState.WaitingForApproval, AgentRunState.Failed) => true,
            (AgentRunState.WaitingForApproval, AgentRunState.TimedOut) => true,
            (AgentRunState.Running, AgentRunState.WaitingForInput) => true,
            (AgentRunState.WaitingForInput, AgentRunState.Running) => true,
            (AgentRunState.WaitingForInput, AgentRunState.Cancelled) => true,
            (AgentRunState.WaitingForInput, AgentRunState.Failed) => true,
            (AgentRunState.WaitingForInput, AgentRunState.TimedOut) => true,
            // A run that waits on a delegated child follows what the child waits for.
            (AgentRunState.WaitingForApproval, AgentRunState.WaitingForInput) => true,
            (AgentRunState.WaitingForInput, AgentRunState.WaitingForApproval) => true,
            _ => false
        };
    }

    /// <summary>
    /// Every state from which <paramref name="next"/> is reachable in one step. Durable stores use
    /// this set as the precondition of a conditional update, so a concurrent writer cannot skip a transition.
    /// </summary>
    public static IReadOnlyList<AgentRunState> SourcesOf(AgentRunState next)
        => Enum.GetValues<AgentRunState>().Where(current => CanTransition(current, next)).ToArray();
}
