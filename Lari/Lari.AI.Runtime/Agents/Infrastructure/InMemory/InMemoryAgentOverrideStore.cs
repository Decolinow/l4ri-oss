using System.Collections.Concurrent;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;

namespace Lari.AI.Runtime.Agents.Infrastructure.InMemory;

/// <summary>Process-local <see cref="IAgentOverrideStore"/>: customizations are lost on restart. A durable adapter replaces it.</summary>
public sealed class InMemoryAgentOverrideStore : IAgentOverrideStore
{
    private readonly ConcurrentDictionary<string, AgentOverride> _overrides = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask<AgentOverride?> GetAsync(string tenantId, Guid agentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _overrides.TryGetValue(Key(tenantId, agentId), out var value);
        return ValueTask.FromResult(value);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AgentOverride>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tenantKey = TenantKey(tenantId);
        IReadOnlyList<AgentOverride> result = _overrides
            .Where(pair => pair.Key.StartsWith(tenantKey + "|", StringComparison.Ordinal))
            .Select(pair => pair.Value)
            .ToArray();
        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(AgentOverride value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(value);
        _overrides[Key(value.TenantId, value.AgentId)] = value;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(string tenantId, Guid agentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_overrides.TryRemove(Key(tenantId, agentId), out _));
    }

    private static string TenantKey(string tenantId) => tenantId.Trim().ToLowerInvariant();

    private static string Key(string tenantId, Guid agentId) => $"{TenantKey(tenantId)}|{agentId:N}";
}
