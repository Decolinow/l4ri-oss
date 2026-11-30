using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Memory.Infrastructure.InMemory;

/// <summary>A memory policy store that keeps policies in memory, for a single process.</summary>
public sealed class InMemoryMemoryPolicyStore : IMemoryPolicyStore
{
    private readonly ConcurrentDictionary<string, MemoryGovernancePolicy> _policies =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ValueTask<MemoryGovernancePolicy> GetAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => GetAsync(tenantId, agentId: null, cancellationToken);

    /// <inheritdoc />
    public ValueTask<MemoryGovernancePolicy> GetAsync(
        string tenantId,
        AgentId? agentId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedTenant = tenantId.Trim().ToLowerInvariant();
        if (agentId is not null)
        {
            var scopedKey = BuildKey(normalizedTenant, agentId);
            if (_policies.TryGetValue(scopedKey, out var scoped))
            {
                return ValueTask.FromResult(scoped);
            }
        }

        var tenantKey = BuildKey(normalizedTenant, agentId: null);
        return ValueTask.FromResult(
            _policies.GetOrAdd(
                tenantKey,
                _ => MemoryGovernancePolicy.CreateDefault(tenantId)));
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(
        MemoryGovernancePolicy policy,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedTenant = policy.TenantId.Trim().ToLowerInvariant();
        _policies[BuildKey(normalizedTenant, policy.AgentId)] = policy;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MemoryGovernancePolicy>> ListWithRetentionAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<MemoryGovernancePolicy> matches = _policies.Values
            .Where(policy => policy.RetentionPeriod.HasValue)
            .ToArray();
        return ValueTask.FromResult(matches);
    }

    private static string BuildKey(string normalizedTenantId, AgentId? agentId)
        => agentId is null
            ? normalizedTenantId
            : $"{normalizedTenantId}|{agentId.Value}";
}
