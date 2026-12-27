using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Memory.Infrastructure.InMemory;

/// <summary>A memory ranking policy store that keeps policies in memory, for a single process.</summary>
public sealed class InMemoryMemoryRankingPolicyStore : IMemoryRankingPolicyStore
{
    private readonly ConcurrentDictionary<string, MemoryRankingPolicy> _policies = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public Task<MemoryRankingPolicy> GetAsync(
        string tenantId, AgentId? agentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedTenant = tenantId.Trim().ToLowerInvariant();
        if (agentId is not null
            && _policies.TryGetValue(BuildKey(normalizedTenant, agentId), out var scoped))
        {
            return Task.FromResult(scoped);
        }

        // Agent policies inherit the tenant policy when no agent-specific
        // override exists, matching IMemoryPolicyStore governance semantics.
        var key = BuildKey(normalizedTenant, agentId: null);
        // The default of a tenant without a policy is built on each read and not stored (the docs promise it).
        return Task.FromResult(
            _policies.TryGetValue(key, out var tenantPolicy)
                ? tenantPolicy
                : MemoryRankingPolicy.CreateDefault(tenantId));
    }

    /// <inheritdoc />
    public Task UpsertAsync(MemoryRankingPolicy policy, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = BuildKey(policy.TenantId, policy.AgentId);
        _policies[key] = policy;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteAsync(string tenantId, AgentId agentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _policies.TryRemove(BuildKey(tenantId, agentId), out _);
        return Task.CompletedTask;
    }

    private static string BuildKey(string tenantId, AgentId? agentId)
        => agentId is null ? tenantId.Trim().ToLowerInvariant()
           : $"{tenantId.Trim().ToLowerInvariant()}|{agentId}";
}
