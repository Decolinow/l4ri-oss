using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>Reads the saved versions of one agent. A registry that keeps them implements it.</summary>
public interface IAgentVersionHistory
{
    /// <summary>
    /// The versions of the agent visible to <paramref name="tenantId"/>, newest first. Empty when the agent does not exist or the
    /// registry underneath keeps no history.
    /// </summary>
    ValueTask<IReadOnlyList<AgentDefinition>> ListVersionsAsync(
        AgentId agentId,
        string tenantId,
        CancellationToken cancellationToken = default);
}
