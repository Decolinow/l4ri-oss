using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;

namespace Lari.AI.Distribution.Memory.Tests.Infrastructure;

/// <summary>Deterministic control-plane-side stand-in for a real <see cref="IMemoryPolicyStore"/>.</summary>
internal sealed class FakeMemoryPolicyStore : IMemoryPolicyStore
{
    private readonly Dictionary<(string TenantId, AgentId? AgentId), MemoryGovernancePolicy> _policies = [];

    public void Seed(MemoryGovernancePolicy policy) => _policies[(policy.TenantId, policy.AgentId)] = policy;

    public ValueTask<MemoryGovernancePolicy> GetAsync(string tenantId, CancellationToken cancellationToken = default)
        => GetAsync(tenantId, agentId: null);

    public ValueTask<MemoryGovernancePolicy> GetAsync(
        string tenantId, AgentId? agentId, CancellationToken cancellationToken = default)
    {
        _policies.TryGetValue((tenantId, agentId), out var policy);
        return ValueTask.FromResult(policy ?? MemoryGovernancePolicy.CreateDefault(tenantId));
    }

    public ValueTask UpsertAsync(MemoryGovernancePolicy policy, CancellationToken cancellationToken = default)
    {
        Seed(policy);
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<MemoryGovernancePolicy>> ListWithRetentionAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<MemoryGovernancePolicy>>(
            _policies.Values.Where(p => p.RetentionPeriod is not null).ToList());
}
