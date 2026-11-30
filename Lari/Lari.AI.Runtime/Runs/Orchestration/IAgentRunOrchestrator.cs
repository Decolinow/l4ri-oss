using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Runtime.Runs.Orchestration;

/// <summary>
/// Orchestrates a specific run by ensuring single-node execution and handling state transitions.
/// </summary>
public interface IAgentRunOrchestrator
{
    /// <summary>Processes the run and streams its events.</summary>
    IAsyncEnumerable<AgentRunEvent> ProcessRunAsync(AgentRunId runId, string tenantId, CancellationToken cancellationToken = default);
}
