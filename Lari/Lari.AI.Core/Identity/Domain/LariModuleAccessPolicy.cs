using System.Security.Claims;

namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// Shared permission policy for module-owned HTTP adapters. Administrators
/// can operate enabled modules without being assigned every module permission.
/// The policy lives in Core so module packages do not depend on the API host.
/// </summary>
public static class LariModuleAccessPolicy
{
    /// <summary>
    /// Whether the principal holds <paramref name="permission"/>; the Administrator role holds every permission.
    /// </summary>
    public static bool HasPermission(ClaimsPrincipal user, string permission)
        => user.IsInRole(LariRoles.Administrator)
            || HasExplicitPermission(user, permission);

    /// <summary>
    /// True only when the user carries the permission claim: the Administrator role does not count. Use it for a permission that the
    /// module declares grant-restricted (<c>PermissionContribution.RestrictedGrant</c>), where an Administrator must not pass just
    /// because of the role.
    /// </summary>
    public static bool HasExplicitPermission(ClaimsPrincipal user, string permission)
        => user.Claims.Any(claim => claim.Type == LariClaimTypes.Permission
            && string.Equals(claim.Value, permission, StringComparison.OrdinalIgnoreCase));
}
