using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Runs.Domain;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>Executes one attempt of a run on an agent backend and streams its run events.</summary>
public interface IAgentExecutor
{
    /// <summary>
    /// Executes the attempt described by <paramref name="context"/> and yields its events as they happen.
    /// </summary>
    IAsyncEnumerable<AgentRunEvent> ExecuteAsync(
        AgentExecutionContext context,
        CancellationToken cancellationToken = default);
}
