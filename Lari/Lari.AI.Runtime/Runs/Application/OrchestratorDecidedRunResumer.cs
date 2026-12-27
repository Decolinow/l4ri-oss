using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Runs.Application;

/// <summary>
/// Resumes a decided run through the orchestrator for a caller that is not a web request (a channel). A failure outside the
/// run is logged; the recovery of abandoned runs picks the run up again.
/// </summary>
public sealed class OrchestratorDecidedRunResumer(
    IAgentRunOrchestrator orchestrator,
    RunDrainTracker? drain = null,
    ILogger<OrchestratorDecidedRunResumer>? logger = null) : IDecidedRunResumer
{
    /// <inheritdoc />
    public void Resume(AgentRunId runId, string tenantId)
    {
        _ = Task.Run(async () =>
        {
            using var executing = drain?.Enter();
            try
            {
                await foreach (var _ in orchestrator.ProcessRunAsync(runId, tenantId, drain?.ForcedStop ?? CancellationToken.None))
                {
                    // The runtime publishes the events.
                }
            }
            catch (Exception exception)
            {
                logger?.LogError(exception, "Run {RunId} failed while resuming after a decision.", runId.Value);
            }
        });
    }
}
