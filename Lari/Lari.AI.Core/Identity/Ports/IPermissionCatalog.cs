using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>Where a catalogue entry comes from.</summary>
public static class PermissionSources
{
    /// <summary>Source of a permission defined by the platform.</summary>
    public const string Platform = "platform";
    /// <summary>Source of a permission contributed by a tool.</summary>
    public const string Tool = "tool";
    /// <summary>Source of a permission contributed by a module.</summary>
    public const string Module = "module";
}

/// <summary>One permission of the catalogue as the API returns it (<c>grantable</c> is computed for the caller by the controller).</summary>
public sealed record PermissionCatalogEntry(
    string Id,
    string AreaId,
    string Label,
    string Description,
    string Source,
    bool HostLevel,
    IReadOnlyList<string> DeclaredBy)
{
    /// <summary>True for a governance permission (see <see cref="PermissionDefinition.Governance"/>): never part of a registration default.</summary>
    public bool Governance { get; init; }
    /// <summary>True when only a caller that holds the permission can grant it, an Administrator included (declared by a contributor).</summary>
    public bool RestrictedGrant { get; init; }
}

/// <summary>An area with its tenant-level permissions (never the host-level ones).</summary>
public sealed record PermissionCatalogArea(string Id, string Label, int Order, IReadOnlyList<PermissionCatalogEntry> Permissions);

/// <summary>The catalogue visible to one tenant: the areas with their tenant-level permissions, and the host-level permissions apart.</summary>
public sealed record PermissionCatalogSnapshot(
    IReadOnlyList<PermissionCatalogArea> Areas,
    IReadOnlyList<PermissionCatalogEntry> HostLevel)
{
    /// <summary>True when <paramref name="permission"/> is a tenant-level permission of the catalogue (a host-level one is not).</summary>
    public bool ContainsTenantLevel(string permission)
        => Areas.Any(area => area.Permissions.Any(entry => string.Equals(entry.Id, permission, StringComparison.OrdinalIgnoreCase)));

    /// <summary>True when <paramref name="permission"/> is listed for this tenant and declared grant-restricted (see <see cref="PermissionCatalogEntry.RestrictedGrant"/>).</summary>
    public bool IsRestrictedGrant(string permission)
        => Areas.Any(area => area.Permissions.Any(entry => entry.RestrictedGrant && string.Equals(entry.Id, permission?.Trim(), StringComparison.OrdinalIgnoreCase)));
}

/// <summary>
/// The permission catalogue: the platform table (<see cref="LariPermissionCatalog"/>), the permissions that the tools visible to the tenant
/// declare in <c>RequiredPermissions</c>, and the permissions that modules contribute (<see cref="IPermissionCatalogContributor"/>).
/// </summary>
public interface IPermissionCatalog
{
    /// <summary>
    /// Returns the permissions known in the tenant, from the platform, the tools and the modules.
    /// </summary>
    ValueTask<PermissionCatalogSnapshot> GetAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Drops the memoized catalogue (a module enablement changed); the next call rebuilds it.</summary>
    void Invalidate(string? tenantId = null);
}
