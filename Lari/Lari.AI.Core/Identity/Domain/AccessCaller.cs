using System.Security.Claims;

namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// The access of the caller of an administrative operation: who they are and which permissions they hold right now. The escalation
/// rules (a caller grants only what they hold) are evaluated against this value, never against a request body.
/// </summary>
public sealed record AccessCaller(
    string UserId,
    string TenantId,
    IReadOnlySet<string> Permissions,
    bool IsAdministrator)
{
    /// <summary>Whether the caller holds <paramref name="permission"/> (compared after trimming).</summary>
    public bool Holds(string permission) => Permissions.Contains(permission.Trim());

    /// <summary>Builds the caller from the claims the bearer handler emitted (<c>lari:permission</c>, the Administrator role, the tenant and user ids).</summary>
    public static AccessCaller FromPrincipal(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return new AccessCaller(
            user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? string.Empty,
            user.FindFirst(LariClaimTypes.TenantId)?.Value ?? string.Empty,
            user.FindAll(LariClaimTypes.Permission)
                .Select(claim => claim.Value.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            user.IsInRole(LariRoles.Administrator));
    }

    /// <summary>Builds the caller from an effective access resolved by the access resolver.</summary>
    public static AccessCaller FromEffective(EffectiveAccess access)
    {
        ArgumentNullException.ThrowIfNull(access);
        return new AccessCaller(
            access.UserId,
            access.TenantId,
            access.Permissions.ToHashSet(StringComparer.OrdinalIgnoreCase),
            access.IsAdministrator);
    }
}
