using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>
/// Persists the per-tenant customizations of host-defined agents (<see cref="AgentOverride"/>). One record per tenant and
/// agent. Every read and write is scoped to the tenant: one tenant never sees or changes another tenant's override.
/// </summary>
public interface IAgentOverrideStore
{
    /// <summary>Returns the tenant's override of the agent, or <c>null</c> when there is none.</summary>
    ValueTask<AgentOverride?> GetAsync(string tenantId, Guid agentId, CancellationToken cancellationToken = default);

    /// <summary>Lists every override of the tenant.</summary>
    ValueTask<IReadOnlyList<AgentOverride>> ListAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces the tenant's override of the agent.</summary>
    ValueTask UpsertAsync(AgentOverride value, CancellationToken cancellationToken = default);

    /// <summary>Removes the override; false when there was none.</summary>
    ValueTask<bool> DeleteAsync(string tenantId, Guid agentId, CancellationToken cancellationToken = default);
}
