using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Core.Memory.Ports;

/// <summary>Stores the memory ranking policies, per tenant and optionally per agent.</summary>
public interface IMemoryRankingPolicyStore
{
    /// <summary>
    /// Returns the policy of the agent, or the tenant-wide one, or the default when none is stored.
    /// </summary>
    Task<MemoryRankingPolicy> GetAsync(
        string tenantId, AgentId? agentId, CancellationToken cancellationToken = default);

    /// <summary>Stores the policy, replacing the one of the same tenant and agent.</summary>
    Task UpsertAsync(MemoryRankingPolicy policy, CancellationToken cancellationToken = default);
}
