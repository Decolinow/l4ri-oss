using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Core.Memory.Ports;

/// <summary>
/// Stores the memory governance policies: whether memory is on and the retention period, per tenant and optionally per agent.
/// </summary>
public interface IMemoryPolicyStore
{
    /// <summary>Returns the tenant-wide policy; the default policy when none is stored.</summary>
    ValueTask<MemoryGovernancePolicy> GetAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the policy of the agent; falls back to the tenant-wide policy when the agent has none.
    /// </summary>
    ValueTask<MemoryGovernancePolicy> GetAsync(
        string tenantId,
        AgentId? agentId,
        CancellationToken cancellationToken = default);

    /// <summary>Stores the policy, replacing the one of the same tenant and agent.</summary>
    ValueTask UpsertAsync(
        MemoryGovernancePolicy policy,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists every policy that has a <see cref="MemoryGovernancePolicy.RetentionPeriod"/>, tenant-wide and agent-scoped. A policy
    /// without a retention period (an explicit "never expire", agent-scoped included) is not listed; the sweep resolves the policy
    /// that governs a memory through <see cref="GetAsync(string, AgentId?, CancellationToken)"/>.
    /// </summary>
    ValueTask<IReadOnlyList<MemoryGovernancePolicy>> ListWithRetentionAsync(
        CancellationToken cancellationToken = default);
}
