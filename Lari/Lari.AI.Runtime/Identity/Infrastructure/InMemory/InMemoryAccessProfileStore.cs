using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Identity.Infrastructure.InMemory;

/// <summary>
/// In-memory <see cref="IAccessProfileStore"/>: one dictionary per tenant, a lock around every write so the unique name key and the
/// version compare-and-swap behave as the unique indexes and the conditional updates of the database stores do.
/// </summary>
public sealed class InMemoryAccessProfileStore : IAccessProfileStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, AccessProfile>> _tenants = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AccessProfile>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tenant = Tenant(tenantId);
        lock (_gate)
        {
            IReadOnlyList<AccessProfile> list = _tenants.TryGetValue(tenant, out var profiles)
                ? profiles.Values
                    .OrderBy(profile => profile.NameKey, StringComparer.Ordinal)
                    .ThenBy(profile => profile.Id, StringComparer.Ordinal)
                    .ToArray()
                : [];
            return ValueTask.FromResult(list);
        }
    }

    /// <inheritdoc />
    public ValueTask<AccessProfile?> GetAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tenant = Tenant(tenantId);
        var key = AccessProfileRules.NormalizeId(id);
        lock (_gate)
        {
            AccessProfile? found = null;
            if (_tenants.TryGetValue(tenant, out var profiles))
            {
                profiles.TryGetValue(key, out found);
            }

            return ValueTask.FromResult(found);
        }
    }

    /// <inheritdoc />
    public ValueTask<AccessProfileWriteResult> CreateAsync(AccessProfile profile, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = Normalize(profile) with { Version = 1 };
        lock (_gate)
        {
            if (!_tenants.TryGetValue(normalized.TenantId, out var profiles))
            {
                profiles = new Dictionary<string, AccessProfile>(StringComparer.Ordinal);
                _tenants[normalized.TenantId] = profiles;
            }

            if (profiles.ContainsKey(normalized.Id))
            {
                return ValueTask.FromResult(new AccessProfileWriteResult(AccessProfileWriteStatus.IdTaken, null));
            }

            if (profiles.Values.Any(existing => existing.NameKey == normalized.NameKey))
            {
                return ValueTask.FromResult(new AccessProfileWriteResult(AccessProfileWriteStatus.NameTaken, null));
            }

            profiles[normalized.Id] = normalized;
            return ValueTask.FromResult(new AccessProfileWriteResult(AccessProfileWriteStatus.Created, normalized));
        }
    }

    /// <inheritdoc />
    public ValueTask<AccessProfileWriteResult> ReplaceAsync(
        AccessProfile profile,
        long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = Normalize(profile);
        lock (_gate)
        {
            if (!_tenants.TryGetValue(normalized.TenantId, out var profiles)
                || !profiles.TryGetValue(normalized.Id, out var current))
            {
                return ValueTask.FromResult(new AccessProfileWriteResult(AccessProfileWriteStatus.NotFound, null));
            }

            if (current.Version != expectedVersion)
            {
                return ValueTask.FromResult(new AccessProfileWriteResult(AccessProfileWriteStatus.VersionConflict, current));
            }

            if (profiles.Values.Any(existing => existing.Id != normalized.Id && existing.NameKey == normalized.NameKey))
            {
                return ValueTask.FromResult(new AccessProfileWriteResult(AccessProfileWriteStatus.NameTaken, null));
            }

            var saved = normalized with
            {
                Version = expectedVersion + 1,
                CreatedAt = current.CreatedAt,
                CreatedBy = current.CreatedBy
            };
            profiles[saved.Id] = saved;
            return ValueTask.FromResult(new AccessProfileWriteResult(AccessProfileWriteStatus.Replaced, saved));
        }
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tenant = Tenant(tenantId);
        var key = AccessProfileRules.NormalizeId(id);
        lock (_gate)
        {
            return ValueTask.FromResult(_tenants.TryGetValue(tenant, out var profiles) && profiles.Remove(key));
        }
    }

    /// <inheritdoc />
    public ValueTask<int> CountAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tenant = Tenant(tenantId);
        lock (_gate)
        {
            return ValueTask.FromResult(_tenants.TryGetValue(tenant, out var profiles) ? profiles.Count : 0);
        }
    }

    private static AccessProfile Normalize(AccessProfile profile)
        => profile with
        {
            Id = AccessProfileRules.NormalizeId(profile.Id),
            TenantId = Tenant(profile.TenantId),
            NameKey = AccessProfileRules.NameKey(profile.Name),
            Permissions = AccessProfileRules.NormalizePermissions(profile.Permissions),
            BuiltIn = false
        };

    private static string Tenant(string tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? throw new ArgumentException("Tenant id is required.", nameof(tenantId))
            : tenantId.Trim().ToLowerInvariant();
}
