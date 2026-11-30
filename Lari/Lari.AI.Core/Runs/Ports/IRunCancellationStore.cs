using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Runs.Ports;

/// <summary>
/// Durable, cross-node signal that a run's client has asked for it to stop
/// (the "cancel an active run" request). Decoupled from the in-process
/// <see cref="CancellationToken"/> passed to <c>IAgentRunOrchestrator.ProcessRunAsync</c>
/// because the API instance that receives the cancel request is not
/// necessarily the instance actually processing the run — the orchestrator
/// that owns the run polls <see cref="IsCancellationRequestedAsync"/> and
/// cancels its own local token when it observes a request.
/// </summary>
public interface IRunCancellationStore
{
    /// <summary>Records that the run should be cancelled.</summary>
    ValueTask RequestCancellationAsync(AgentRunId runId, CancellationToken cancellationToken = default);

    /// <summary>Whether cancellation of the run was requested.</summary>
    ValueTask<bool> IsCancellationRequestedAsync(AgentRunId runId, CancellationToken cancellationToken = default);

    /// <summary>Removes the flag once a run reaches a terminal state, so a later run reusing the same id starts clean.</summary>
    ValueTask ClearAsync(AgentRunId runId, CancellationToken cancellationToken = default);
}
