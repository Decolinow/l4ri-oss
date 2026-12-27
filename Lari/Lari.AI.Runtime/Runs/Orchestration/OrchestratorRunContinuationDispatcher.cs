using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Errors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Orchestration;

/// <summary>
/// Continues a run by processing it through the host's <see cref="IAgentRunOrchestrator"/> in the background, so the
/// continuation gets its own lease, heartbeat and cancellation token, and its events go to the run's own stream.
/// </summary>
public sealed class OrchestratorRunContinuationDispatcher : IRunContinuationDispatcher
{
    private readonly IServiceProvider _services;
    private readonly ILogger<OrchestratorRunContinuationDispatcher>? _logger;

    /// <summary>Creates the dispatcher; the orchestrator is taken from the services.</summary>
    public OrchestratorRunContinuationDispatcher(
        IServiceProvider services,
        ILogger<OrchestratorRunContinuationDispatcher>? logger = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _logger = logger;
    }

    /// <inheritdoc />
    public ValueTask DispatchAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default)
    {
        // The work outlives the caller's token on purpose: the run must continue even if the call that produced
        // its result was cancelled.
        _ = Task.Run(() => ProcessAsync(runId, tenantId), CancellationToken.None);
        return ValueTask.CompletedTask;
    }

    private async Task ProcessAsync(AgentRunId runId, string tenantId)
    {
        try
        {
            // Resolved here, not in the constructor: the orchestrator depends on the runtime, which holds this
            // dispatcher.
            var orchestrator = _services.GetRequiredService<IAgentRunOrchestrator>();
            await foreach (var _ in orchestrator.ProcessRunAsync(runId, tenantId))
            {
                // The runtime publishes the events; subscribers read them from the event bus.
            }
        }
        catch (RunLeaseLostException)
        {
            // Another worker owns the run now (its lease was taken over): this one must not fail it or write for it.
            _logger?.LogWarning("Run {RunId} was taken over by another worker; this worker stopped and wrote nothing more.", runId.Value);
        }
        catch (Exception exception)
        {
            LogFailure(exception, runId);
            await FailAsync(runId, tenantId, exception);
        }
    }

    // The same levels as the background dispatch of the web host: an expected outcome is not an Error with a stack trace, and a
    // failure the runtime already logged once is not logged again.
    private void LogFailure(Exception exception, AgentRunId runId)
    {
        if (exception.Data.Contains("lari.logged"))
        {
            _logger?.LogDebug("Dispatched continuation of run {RunId} ended by the runtime after a failure it already logged ({ExceptionType}).", runId.Value, exception.GetType().Name);
            return;
        }

        switch (FailureClassification.Classify(exception))
        {
            // No token is available here, so a cancellation-shaped exception is not proven to be a cancellation (an HttpClient
            // timeout is one too): it is a Warning, never an Information.
            case FailureLogKind.Cancelled or FailureLogKind.ModuleRefusal or FailureLogKind.Operational:
                _logger?.LogWarning(
                    "Dispatched continuation of run {RunId} failed: {ExceptionType}: {Reason}",
                    runId.Value,
                    exception.GetType().Name,
                    exception.Message);
                break;
            default:
                _logger?.LogError(exception, "Dispatched continuation of run {RunId} failed.", runId.Value);
                break;
        }
    }

    /// <summary>
    /// The net for a failure outside the orchestrator and the runtime, which end a run themselves when it fails
    /// inside them: the run ends <c>Failed</c> with one <c>RunFailed</c> event, unless it is already terminal or
    /// paused for an approval or an answer (a resumable run is left as it is).
    /// </summary>
    private async Task FailAsync(AgentRunId runId, string tenantId, Exception exception)
    {
        try
        {
            var runStore = _services.GetService<IRunStore>();
            var eventBus = _services.GetService<IRunEventBus>();
            if (runStore is null || eventBus is null)
            {
                return;
            }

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
            _logger?.LogError(
                fallbackException,
                "Run {RunId} could not be marked failed after a dispatched continuation failed.",
                runId.Value);
        }
    }
}
