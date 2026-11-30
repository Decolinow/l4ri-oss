using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;

/// <summary>A retrieval policy store that keeps policies in memory, for a single process.</summary>
public sealed class InMemoryRagPolicyStore : IRagPolicyStore
{
    private readonly ConcurrentDictionary<string, RagPolicy> _policies =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ValueTask<RagPolicy?> GetAsync(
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
    public ValueTask<IReadOnlyList<RagPolicy>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantId);
        var normalizedTenant = NormalizeTenant(tenantId);
        return ValueTask.FromResult<IReadOnlyList<RagPolicy>>(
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
        RagPolicy policy,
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
