using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Distribution.Retrieval.Tests.Infrastructure;

internal sealed class FakeRagPolicyStore : IRagPolicyStore
{
    private readonly Dictionary<(Guid Id, string TenantId), RagPolicy> _policies = [];

    public void Seed(RagPolicy policy) => _policies[(policy.Id, policy.TenantId)] = policy;

    public ValueTask<RagPolicy?> GetAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
    {
        _policies.TryGetValue((id, tenantId), out var policy);
        return ValueTask.FromResult(policy);
    }

    public ValueTask<IReadOnlyList<RagPolicy>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<RagPolicy>>(
            _policies.Values.Where(p => p.TenantId == tenantId).ToList());

    public ValueTask UpsertAsync(RagPolicy policy, CancellationToken cancellationToken = default)
    {
        Seed(policy);
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> DeleteAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(_policies.Remove((id, tenantId)));
}
