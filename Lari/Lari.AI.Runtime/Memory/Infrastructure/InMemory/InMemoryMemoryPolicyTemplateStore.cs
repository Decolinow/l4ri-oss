using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Memory.Infrastructure.InMemory;

/// <summary>A memory policy template store that keeps templates in memory, for a single process.</summary>
public sealed class InMemoryMemoryPolicyTemplateStore : IMemoryPolicyTemplateStore
{
    private readonly ConcurrentDictionary<string, MemoryPolicy> _policies =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ValueTask<MemoryPolicy?> GetAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var normalizedTenant = NormalizeTenant(tenantId);
        return ValueTask.FromResult(
            _policies.TryGetValue(BuildKey(normalizedTenant, id), out var policy)
                ? policy
                : null);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<MemoryPolicy>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var normalizedTenant = NormalizeTenant(tenantId);
        return ValueTask.FromResult<IReadOnlyList<MemoryPolicy>>(
            _policies.Values
                .Where(policy =>
                    // The same normalization as the key of Upsert and Get: a stored tenant id with spaces still lists.
                    NormalizeTenant(policy.TenantId).Equals(
                        normalizedTenant,
                        StringComparison.OrdinalIgnoreCase))
                .OrderBy(policy => policy.Name)
                .ToArray());
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(
        MemoryPolicy policy,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.Name);
        _policies[BuildKey(
            NormalizeTenant(policy.TenantId),
            policy.Id)] = policy;
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        return ValueTask.FromResult(_policies.TryRemove(
            BuildKey(NormalizeTenant(tenantId), id),
            out _));
    }

    private static string NormalizeTenant(string tenantId)
        => tenantId.Trim().ToLowerInvariant();

    private static string BuildKey(string normalizedTenantId, Guid id)
        => $"{normalizedTenantId}|{id:N}";
}
