using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>Records which steps of a run were begun and completed, so a step is not executed twice.</summary>
public interface IRunStepIdempotencyStore
{
    /// <summary>
    /// Claims the step for the caller. Returns <c>false</c> when the step is already begun or completed. A step that
    /// was begun and never completed can be begun again once the store's begin lease has passed, because the caller that
    /// began it is gone; a completed step can never be begun again. The lease must be longer than the longest call
    /// the step can make, or a slow call runs twice.
    /// </summary>
    ValueTask<bool> TryBeginAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        CancellationToken cancellationToken = default);

    /// <summary>Stores the response of the step and marks it completed.</summary>
    ValueTask CompleteAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        string response,
        bool isError,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes completed steps whose completion is older than <paramref name="completedBefore"/> and returns how many were
    /// removed. A step that was begun and not completed is never deleted: removing it would let a running step start again.
    /// </summary>
    ValueTask<int> RemoveExpiredAsync(
        DateTimeOffset completedBefore,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes every step record of the runs, begun or completed, for a deleted conversation (the stored response of a step can hold a
    /// tool result). Returns how many were removed.
    /// </summary>
    /// <remarks>A default member that removes nothing, so a third-party store compiles; the shipped stores override it.</remarks>
    ValueTask<int> DeleteByRunsAsync(IReadOnlyCollection<AgentRunId> runIds, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(0);

    /// <summary>Returns the record of the step, or <c>null</c> when it was never begun.</summary>
    ValueTask<RunStepIdempotencyRecord?> GetAsync(
        AgentRunId runId,
        string stepType,
        string stepKey,
        CancellationToken cancellationToken = default);
}
