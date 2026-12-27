namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// The lifecycle state of a run. See <see cref="AgentRunTransitions"/> for the allowed changes.
/// </summary>
public enum AgentRunState
{
    /// <summary>The run exists and has not been queued.</summary>
    Created,
    /// <summary>The run is waiting to start.</summary>
    Queued,
    /// <summary>The run is executing.</summary>
    Running,
    /// <summary>The run is paused until a tool call is approved or rejected.</summary>
    WaitingForApproval,
    /// <summary>The run ended successfully. Terminal.</summary>
    Completed,
    /// <summary>The run ended with an error. Terminal.</summary>
    Failed,
    /// <summary>The run was cancelled. Terminal.</summary>
    Cancelled,
    /// <summary>The run exceeded its time limit. Terminal.</summary>
    TimedOut,
    /// <summary>
    /// The run is paused until its user answers or dismisses a question it asked. Kept apart from <see cref="WaitingForApproval"/>:
    /// no approval permission applies to it. Appended last: stored values are numeric.
    /// </summary>
    WaitingForInput,
    /// <summary>
    /// A limit of the run stopped it (iterations, tool calls, the cost ceiling, a repeated call), or it used up its task budget. Terminal.
    /// Appended last: stored values are numeric.
    /// </summary>
    Capped
}
