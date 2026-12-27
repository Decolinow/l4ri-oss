using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Runs.Application;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Runs a run in the background for the web entry points (the runs controller, the approvals controller and the hub).
/// The orchestrator and the runtime end a run themselves when it fails inside them; this is the net for a failure
/// outside them, so that a run that was started here never stays <c>Running</c> because a task was discarded.
/// </summary>
public static class BackgroundRunDispatch
{
    /// <summary>
    /// Enumerates <see cref="IAgentRunOrchestrator.ProcessRunAsync"/> to its end. When it throws, the run is ended
    /// <c>Failed</c> with one <c>RunFailed</c> event, unless it is already terminal or is waiting for approval (a
    /// resumable run is left as it is). Nothing is thrown: an exception that escaped a discarded task would be lost.
    /// </summary>
    /// <param name="orchestrator">Processes the run.</param>
    /// <param name="runStore">Used to end the run as failed when processing throws.</param>
    /// <param name="eventBus">Receives the <c>RunFailed</c> event of a run ended here.</param>
    /// <param name="logger">Receives the failure or takeover entries.</param>
    /// <param name="runId">The run to process.</param>
    /// <param name="tenantId">Captured by the caller while its request is alive; never read from a request here.</param>
    /// <param name="drain">When given, the run is counted while it executes so a stopping host waits for it, and it is cancelled when the host's drain time is over.</param>
    public static async Task RunAsync(
        IAgentRunOrchestrator orchestrator,
        IRunStore runStore,
        IRunEventBus eventBus,
        ILogger logger,
        AgentRunId runId,
        string tenantId,
        RunDrainTracker? drain = null)
    {
        using var executing = drain?.Enter();
        try
        {
            await foreach (var _ in orchestrator.ProcessRunAsync(runId, tenantId, drain?.ForcedStop ?? CancellationToken.None))
            {
                // The runtime publishes the events; the subscribers read them from the event bus.
            }
        }
        catch (RunLeaseLostException)
        {
            // Another worker owns the run now (its lease was taken over): this one must not fail it or write for it.
            logger.LogWarning("Run {RunId} was taken over by another worker; this worker stopped and wrote nothing more.", runId.Value);
        }
        catch (Exception exception)
        {
            if (exception.Data.Contains("lari.logged"))
            {
                // The runtime already logged this failure once and ended the run: no second error entry for the same fault.
                logger.LogDebug("Run {RunId} ended by the runtime after a failure it already logged ({ExceptionType}).", runId.Value, exception.GetType().Name);
            }
            else
            {
                LogFailure(logger, exception, runId);
            }

            await FailAsync(runStore, eventBus, logger, runId, tenantId, exception);
        }
    }

    /// <summary>
    /// An expected outcome is not an Error with a stack trace: a cancellation, a refused module or a provider/request failure is a
    /// Warning without the stack. Only an unexpected exception keeps the Error with its stack. The run still ends as before.
    /// </summary>
    private static void LogFailure(ILogger logger, Exception exception, AgentRunId runId)
    {
        switch (FailureClassification.Classify(exception))
        {
            // No token is available here, so a cancellation-shaped exception is not proven to be a cancellation (an HttpClient
            // timeout is one too): it is a Warning, never an Information, and the run still ends Failed.
            case FailureLogKind.Cancelled or FailureLogKind.ModuleRefusal or FailureLogKind.Operational:
                logger.LogWarning(
                    "Run {RunId} failed in the background: {ExceptionType}: {Reason}",
                    runId.Value,
                    exception.GetType().Name,
                    exception.Message);
                break;
            default:
                logger.LogError(exception, "Run {RunId} failed in the background.", runId.Value);
                break;
        }
    }

    private static async Task FailAsync(
        IRunStore runStore,
        IRunEventBus eventBus,
        ILogger logger,
        AgentRunId runId,
        string tenantId,
        Exception exception)
    {
        try
        {
            var run = await runStore.GetAsync(runId, tenantId, CancellationToken.None);
            if (run is null
                || AgentRunTransitions.IsTerminal(run.State)
                || AgentRunTransitions.IsPaused(run.State))
            {
                return;
            }

            await runStore.CompleteAsync(
                new RunCompletion(runId, AgentRunState.Failed, DateTimeOffset.UtcNow, exception.Message),
                CancellationToken.None);

            var lastSequence = await eventBus.GetLastSequenceAsync(runId, CancellationToken.None);
            await eventBus.PublishAsync(
                new AgentRunEvent(AgentRunEventType.RunFailed, exception.Message, DateTimeOffset.UtcNow)
                {
                    RunId = runId,
                    TenantId = tenantId,
                    Sequence = lastSequence + 1,
                    Error = AgentRunError.FromException(exception)
                },
                CancellationToken.None);
        }
        catch (Exception fallbackException)
        {
            logger.LogError(
                fallbackException,
                "Run {RunId} could not be marked failed after a background failure.",
                runId.Value);
        }
    }
}
