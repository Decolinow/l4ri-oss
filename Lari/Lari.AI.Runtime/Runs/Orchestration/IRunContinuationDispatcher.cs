using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Runtime.Runs.Orchestration;

/// <summary>
/// Starts the continuation of a run that is ready to go on, as its own unit of work: a parent whose delegated
/// child has finished, for example. The continuation runs under the run's own lease, heartbeat and token, not
/// inside the call that produced the result it waits for.
/// </summary>
public interface IRunContinuationDispatcher
{
    /// <summary>
    /// Hands the run over for continuation and returns without waiting for it. The dispatched work resumes the run
    /// as an ordinary <c>ResumeAsync</c> would.
    /// </summary>
    ValueTask DispatchAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default);
}
