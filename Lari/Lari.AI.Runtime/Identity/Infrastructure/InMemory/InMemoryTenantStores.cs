using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Identity.Infrastructure.InMemory;

/// <summary>A tenant store that keeps tenants in memory, for a single process.</summary>
public sealed class InMemoryTenantStore : ITenantStore
{
    private readonly ConcurrentDictionary<string, Tenant> _tenants =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    /// <inheritdoc />
    public ValueTask<Tenant?> GetAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _tenants.TryGetValue(NormalizeTenantId(tenantId), out var tenant);
        return ValueTask.FromResult(tenant);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<Tenant>> ListAsync(
        bool includeDeleted = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tenants = _tenants.Values
            .Where(tenant => includeDeleted || tenant.Status != TenantStatus.Deleted)
            .OrderByDescending(tenant => tenant.IsFirst)
            .ThenBy(tenant => tenant.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<Tenant>>(tenants);
    }

    /// <inheritdoc />
    public ValueTask<Tenant> CreateAsync(
        Tenant tenant,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = Normalize(tenant);

        lock (_gate)
        {
            if (!_tenants.TryAdd(normalized.Id, normalized))
            {
                throw new InvalidOperationException(
                    $"Tenant '{normalized.Id}' already exists.");
            }

            if (normalized.IsFirst
                && _tenants.Values.Count(candidate => candidate.IsFirst) != 1)
            {
                _tenants.TryRemove(normalized.Id, out _);
                throw new InvalidOperationException(
                    "Only one first tenant can exist.");
            }
        }

        return ValueTask.FromResult(normalized);
    }

    /// <inheritdoc />
    public ValueTask<Tenant> UpdateAsync(
        Tenant tenant,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = Normalize(tenant);

        lock (_gate)
        {
            if (!_tenants.TryGetValue(normalized.Id, out var current))
            {
                throw new KeyNotFoundException(
                    $"Tenant '{normalized.Id}' was not found.");
            }

            if (current.IsFirst != normalized.IsFirst)
            {
                throw new InvalidOperationException(
                    "The first tenant marker cannot be changed.");
            }

            if (current.IsFirst && normalized.Status != TenantStatus.Active)
            {
                throw new InvalidOperationException(
                    "The first tenant cannot be suspended or deleted.");
            }

            _tenants[normalized.Id] = normalized;
        }

        return ValueTask.FromResult(normalized);
    }

    /// <inheritdoc />
    public async ValueTask<bool> SoftDeleteAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedId = NormalizeTenantId(tenantId);

        lock (_gate)
        {
            if (!_tenants.TryGetValue(normalizedId, out var current))
            {
                return false;
            }

            if (current.IsFirst)
            {
                throw new InvalidOperationException(
                    "The first tenant cannot be deleted.");
            }

            _tenants[normalizedId] = current with
            {
                Status = TenantStatus.Deleted,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }

        await ValueTask.CompletedTask;
        return true;
    }

    private static Tenant Normalize(Tenant tenant)
    {
        var id = NormalizeTenantId(tenant.Id);
        if (id.Length is < 1 or > 128)
        {
            throw new ArgumentException(
                "Tenant id must contain between 1 and 128 characters.",
                nameof(tenant));
        }

        if (string.IsNullOrWhiteSpace(tenant.DisplayName))
        {
            throw new ArgumentException(
                "Tenant display name is required.",
                nameof(tenant));
        }

        return tenant with
        {
            Id = id,
            DisplayName = tenant.DisplayName.Trim()
        };
    }

    private static string NormalizeTenantId(string tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? throw new ArgumentException("Tenant id is required.", nameof(tenantId))
            : tenantId.Trim().ToLowerInvariant();
}

/// <summary>A store of the global system settings that keeps them in memory, for a single process.</summary>
public sealed class InMemoryGlobalSystemSettingsStore : IGlobalSystemSettingsStore
{
    private readonly object _gate = new();
    private GlobalSystemSettings _settings = GlobalSystemSettings.CreateDefault();

    /// <inheritdoc />
    public ValueTask<GlobalSystemSettings> GetAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return ValueTask.FromResult(_settings);
        }
    }

    /// <inheritdoc />
    public ValueTask UpsertAsync(
        GlobalSystemSettings settings,
        long expectedVersion,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(settings.FirstTenantId))
        {
            throw new ArgumentException(
                "The first tenant id is required.",
                nameof(settings));
        }

        lock (_gate)
        {
            if (_settings.Version != expectedVersion)
            {
                throw new InvalidOperationException(
                    "Global system settings changed since they were read.");
            }

            if (_settings.Version > 0
                && !string.Equals(
                    _settings.FirstTenantId,
                    settings.FirstTenantId,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "The first tenant id cannot be changed.");
            }

            _settings = settings with
            {
                FirstTenantId = settings.FirstTenantId.Trim().ToLowerInvariant(),
                Version = _settings.Version + 1,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>A membership store that keeps memberships in memory, for a single process.</summary>
public sealed class InMemoryTenantMembershipStore : ITenantMembershipStore
{
    private readonly ConcurrentDictionary<string, TenantMembership> _memberships =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ValueTask<TenantMembership?> GetAsync(
        string userId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _memberships.TryGetValue(Key(userId, tenantId), out var membership);
        return ValueTask.FromResult(membership);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<TenantMembership>> ListByUserAsync(
        string userId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedUserId = NormalizePart(userId, nameof(userId));
        var memberships = _memberships.Values
            .Where(membership => membership.UserId.Equals(normalizedUserId, StringComparison.OrdinalIgnoreCase))
            .Where(membership => includeInactive || membership.IsActive)
            .OrderBy(membership => membership.TenantId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<TenantMembership>>(memberships);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<TenantMembership>> ListByTenantAsync(
        string tenantId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedTenantId = NormalizePart(tenantId, nameof(tenantId));
        var memberships = _memberships.Values
            .Where(membership => membership.TenantId.Equals(normalizedTenantId, StringComparison.OrdinalIgnoreCase))
            .Where(membership => includeInactive || membership.IsActive)
            .OrderBy(membership => membership.UserId, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<TenantMembership>>(memberships);
    }

    /// <inheritdoc />
    public async ValueTask<int> CountByTenantAsync(
        string tenantId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        var counts = await CountByTenantsAsync([tenantId], includeInactive, cancellationToken);
        return counts[NormalizePart(tenantId, nameof(tenantId))];
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyDictionary<string, int>> CountByTenantsAsync(
        IReadOnlyCollection<string> tenantIds,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var counts = tenantIds
            .Select(id => NormalizePart(id, nameof(tenantIds)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(id => id, _ => 0, StringComparer.OrdinalIgnoreCase);
        foreach (var membership in _memberships.Values)
        {
            if ((includeInactive || membership.IsActive) && counts.ContainsKey(membership.TenantId))
            {
                counts[membership.TenantId]++;
            }
        }

        return ValueTask.FromResult<IReadOnlyDictionary<string, int>>(counts);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<TenantMembership>> ListByProfileAsync(
        string tenantId,
        string profileId,
        int take,
        bool includeInactive = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedTenantId = NormalizePart(tenantId, nameof(tenantId));
        var normalizedProfileId = NormalizePart(profileId, nameof(profileId));
        var memberships = _memberships.Values
            .Where(membership => membership.TenantId.Equals(normalizedTenantId, StringComparison.OrdinalIgnoreCase))
            .Where(membership => includeInactive || membership.IsActive)
            .Where(membership => membership.ProfileIds.Contains(normalizedProfileId, StringComparer.OrdinalIgnoreCase))
            .OrderBy(membership => membership.UserId, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(0, take))
            .ToArray();
        return ValueTask.FromResult<IReadOnlyList<TenantMembership>>(memberships);
    }

    /// <inheritdoc />
    public ValueTask<int> CountByProfileAsync(
        string tenantId,
        string profileId,
        bool includeInactive = true,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedTenantId = NormalizePart(tenantId, nameof(tenantId));
        var normalizedProfileId = NormalizePart(profileId, nameof(profileId));
        return ValueTask.FromResult(_memberships.Values.Count(membership =>
            membership.TenantId.Equals(normalizedTenantId, StringComparison.OrdinalIgnoreCase)
            && (includeInactive || membership.IsActive)
            && membership.ProfileIds.Contains(normalizedProfileId, StringComparer.OrdinalIgnoreCase)));
    }

    /// <inheritdoc />
    public ValueTask<TenantMembership> UpsertAsync(
        TenantMembership membership,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = Normalize(membership);
        _memberships.AddOrUpdate(
            Key(normalized.UserId, normalized.TenantId),
            normalized,
            (_, current) => normalized with { CreatedAt = current.CreatedAt });
        return ValueTask.FromResult(normalized);
    }

    /// <inheritdoc />
    public ValueTask<bool> DeleteAsync(
        string userId,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(
            _memberships.TryRemove(Key(userId, tenantId), out _));
    }

    private static TenantMembership Normalize(TenantMembership membership)
        => membership with
        {
            UserId = NormalizePart(membership.UserId, nameof(membership.UserId)),
            TenantId = NormalizePart(membership.TenantId, nameof(membership.TenantId)),
            Roles = NormalizeValues(membership.Roles),
            Permissions = NormalizeValues(membership.Permissions),
            ProfileIds = NormalizeValues(membership.ProfileIds).Select(id => id.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray()
        };

    private static IReadOnlyList<string> NormalizeValues(IReadOnlyList<string>? values)
        => (values ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string NormalizePart(string value, string parameterName)
        => string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Value is required.", parameterName)
            : value.Trim().ToLowerInvariant();

    private static string Key(string userId, string tenantId)
        => $"{NormalizePart(userId, nameof(userId))}:{NormalizePart(tenantId, nameof(tenantId))}";
}
