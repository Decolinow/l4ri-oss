using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>
/// Evaluates whether a requesting user may execute a specific agent.
/// </summary>
public interface IAgentAccessPolicy
{
    /// <summary>
    /// Returns whether the user may run the agent. Implementations answer <c>false</c> rather than throw for a denial.
    /// </summary>
    ValueTask<bool> CanRunAsync(
        AgentDefinition agent,
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default);
}
