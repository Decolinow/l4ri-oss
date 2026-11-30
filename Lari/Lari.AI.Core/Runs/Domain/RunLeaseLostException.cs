namespace Lari.AI.Core.Runs.Domain;

/// <summary>
/// Thrown by a run orchestrator when the worker stopped processing a run because it no longer owns it: its lease could
/// not be renewed, or a store refused one of its writes because a newer lease holder has taken over (see
/// <see cref="RunFencing"/>). The run belongs to another worker now, so the caller must not end it, fail it or publish
/// anything for it. It derives from <see cref="OperationCanceledException"/>: to a caller that does not know it, it is
/// the cancellation of the processing it always was.
/// </summary>
public sealed class RunLeaseLostException : OperationCanceledException
{
    /// <summary>Creates the exception for <paramref name="runId"/>.</summary>
    public RunLeaseLostException(AgentRunId runId, Exception? innerException = null)
        : base($"Run {runId.Value} is no longer owned by this worker: its lease was lost or taken over.", innerException)
    {
        RunId = runId;
    }

    /// <summary>The run this worker stopped processing.</summary>
    public AgentRunId RunId { get; }
}
