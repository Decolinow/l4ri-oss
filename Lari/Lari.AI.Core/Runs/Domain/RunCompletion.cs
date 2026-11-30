namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// The terminal outcome of a run. <see cref="FinalState"/> must be one of the terminal states
/// (<see cref="AgentRunTransitions.IsTerminal"/>); a non-terminal state is rejected at construction
/// with <see cref="ArgumentOutOfRangeException"/>.
/// </summary>
public sealed record RunCompletion
{
    /// <summary>
    /// Creates the completion. Throws <see cref="ArgumentOutOfRangeException"/> when <paramref name="FinalState"/> is not terminal.
    /// </summary>
    /// <param name="RunId">The run that ended.</param>
    /// <param name="FinalState">The terminal state it ended in.</param>
    /// <param name="CompletedAt">When it ended.</param>
    /// <param name="ErrorMessage">Why it failed; <c>null</c> when it did not.</param>
    public RunCompletion(
        AgentRunId RunId,
        AgentRunState FinalState,
        DateTimeOffset CompletedAt,
        string? ErrorMessage = null)
    {
        if (!AgentRunTransitions.IsTerminal(FinalState))
        {
            throw new ArgumentOutOfRangeException(
                nameof(FinalState),
                FinalState,
                $"A run completion must use a terminal state; {FinalState} is not terminal.");
        }

        this.RunId = RunId;
        this.FinalState = FinalState;
        this.CompletedAt = CompletedAt;
        this.ErrorMessage = ErrorMessage;
    }

    /// <summary>The run that ended.</summary>
    public AgentRunId RunId { get; init; }

    /// <summary>The terminal state the run ended in.</summary>
    public AgentRunState FinalState { get; init; }

    /// <summary>When the run ended.</summary>
    public DateTimeOffset CompletedAt { get; init; }

    /// <summary>Why the run failed; <c>null</c> when it did not.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// The fencing token (see <see cref="RunFencing"/>) of the worker that ends the run, honoured by
    /// <c>IRunStore.TryCompleteAsync</c>. 0, the default, is an unfenced completion that is never refused.
    /// </summary>
    public long FencingToken { get; init; }
}
