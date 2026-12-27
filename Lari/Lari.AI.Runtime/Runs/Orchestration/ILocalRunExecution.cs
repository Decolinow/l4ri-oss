using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Runtime.Runs.Orchestration;

/// <summary>
/// Implemented by an orchestrator that executes runs in this process without taking the run's coordination lease, so the lock service
/// alone cannot tell whether a run has an executor.
/// </summary>
public interface ILocalRunExecution
{
    /// <summary>
    /// Holds a run that this orchestrator is not executing, so that it does not start while the hold lasts. Returns <c>null</c> when the
    /// orchestrator is executing the run.
    /// </summary>
    IDisposable? TryHoldIdleRun(AgentRunId runId);
}
