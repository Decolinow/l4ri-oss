namespace Lari.AI.Core.Identity.Ports;

/// <summary>
/// A permission a module wants listed in the catalogue, with the text a person reads. <see cref="RestrictedGrant"/> marks a permission
/// that only a caller who holds it can grant, an Administrator included (separation of duties); it defaults to false, so a contributor
/// written before the flag existed is unchanged.
/// </summary>
public sealed record PermissionContribution(
    string Id,
    string Label,
    string Description,
    string? AreaId = null,
    string? AreaLabel = null)
{
    /// <summary>
    /// True when the permission is grantable only by a caller that holds it. The built-in Administrator profile never contains such a
    /// permission, so an Administrator can neither put it in a profile nor assign a profile that contains it. List the id for every
    /// tenant (whether or not the module is enabled): a tenant that does not see the id in the catalogue does not apply the rule to it.
    /// </summary>
    public bool RestrictedGrant { get; init; }
}

/// <summary>
/// Lets a module that guards its own HTTP adapter with <see cref="Domain.LariModuleAccessPolicy"/> list its permissions in the catalogue
/// (<c>GET /api/admin/permissions</c>) with labels. A contributor never adds an id the module does not check, and never lists a platform
/// (<c>lari.*</c>) or host-level id. A module that sets <see cref="PermissionContribution.RestrictedGrant"/> must also check the permission with
/// <see cref="Domain.LariModuleAccessPolicy.HasExplicitPermission"/>, which does not let the Administrator role through.
/// </summary>
public interface IPermissionCatalogContributor
{
    /// <summary>Returns the permissions this contributor adds for the tenant.</summary>
    IReadOnlyList<PermissionContribution> GetPermissions(string tenantId);
}
