using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Observability.Application;

namespace Lari.AI.Runtime.Runs.Orchestration;

/// <summary>
/// Tells a cancellation that the system caused from one that a person asked for, and counts the first kind as a run failure with the reason
/// <c>cancelled_by_system</c> (<c>lari.agent.run_failures</c>). A person cancels through the cancellation store (<c>POST .../cancel</c> sets the
/// flag and the watcher of the orchestrator cancels the run, or the runtime ends a run that waits for an approval). The system cancels through
/// the token that its own host passes to <see cref="IAgentRunOrchestrator.ProcessRunAsync"/> (a shutdown, a stopping worker): that token is
/// cancelled and no cancel request exists in the store. A budget stop and a run that exceeds its maximum duration are already failures with
/// their own reasons (<c>budget_exceeded</c>, <c>timeout</c>); a worker that lost its lease writes nothing about the run and counts nothing.
/// </summary>
internal static class RunCancellationOrigin
{
    /// <summary>
    /// Counts <paramref name="evt"/> when it is the terminal <c>RunCancelled</c> event of the run itself (not of a delegated child) and the
    /// system caused it. Never throws: a store that cannot answer means the origin is unknown, and an unknown origin is not counted.
    /// </summary>
    public static async ValueTask RecordIfCausedBySystemAsync(
        AgentRunEvent evt,
        AgentRunId runId,
        CancellationToken hostToken,
        IRunCancellationStore cancellationStore)
    {
        if (evt.Type != AgentRunEventType.RunCancelled || evt.RunId != runId || evt.SourceRunId is not null || !hostToken.IsCancellationRequested)
        {
            return;
        }

        try
        {
            if (await cancellationStore.IsCancellationRequestedAsync(runId, CancellationToken.None))
            {
                return;
            }
        }
        catch (Exception)
        {
            return;
        }

        LariDiagnostics.RunFailuresCounter.Add(1, new KeyValuePair<string, object?>("reason", RunFailureReasons.CancelledBySystem));
    }
}
