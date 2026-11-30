using Lari.AI.Core.Agents.Domain;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>Read access to the agents visible to a tenant.</summary>
public interface IAgentRegistry
{
    /// <summary>
    /// Returns the agent when it is visible to <paramref name="tenantId"/>: owned by that tenant, or system-shared
    /// (empty <c>TenantId</c>). Another tenant's agent is never returned, even when its id is known.
    /// </summary>
    ValueTask<AgentDefinition?> GetAsync(
        AgentId agentId,
        string tenantId,
        AgentVersionId? versionId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists agents visible to <paramref name="tenantId"/>: agents owned by
    /// that tenant plus system-shared agents (empty <c>TenantId</c>). Other
    /// tenants' private agents are filtered by the store and never
    /// materialized for the caller. There is no unscoped listing.
    /// </summary>
    ValueTask<IReadOnlyList<AgentDefinition>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default);
}

/// <summary>An <see cref="IAgentRegistry"/> that can also register and delete agents.</summary>
public interface IMutableAgentRegistry : IAgentRegistry
{
    /// <summary>Creates or replaces the agent for its tenant.</summary>
    ValueTask RegisterAsync(
        AgentDefinition agent,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the agent owned by the tenant; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteAsync(
        AgentId agentId,
        string tenantId,
        CancellationToken cancellationToken = default);
}
