using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Identity.Application;

/// <summary>Why a caller may not grant a permission (the <c>reason</c> of a refusal and of the catalogue entry).</summary>
public static class GrantRefusalReasons
{
    /// <summary>The caller does not hold the permission.</summary>
    public const string NotHeld = "not_held";

    /// <summary>The permission is declared grant-restricted: only a caller that holds it can grant it, an Administrator included.</summary>
    public const string RestrictedGrant = "restricted_grant";
}

/// <summary>A permission the caller may not grant, and why (<see cref="GrantRefusalReasons"/>).</summary>
public sealed record GrantRefusal(string Permission, string Reason)
{
    /// <summary>The sentence for a permission put in a profile.</summary>
    public string Message => Reason == GrantRefusalReasons.RestrictedGrant
        ? $"The permission '{Permission}' is grant-restricted: only someone who holds it can grant it, an Administrator included."
        : $"You cannot grant the permission '{Permission}' because you do not hold it.";

    /// <summary>The sentence for a profile that contains the permission.</summary>
    public string AssignMessage(string profileName) => Reason == GrantRefusalReasons.RestrictedGrant
        ? $"You cannot assign the access profile '{profileName}' because it grants the permission '{Permission}', which is grant-restricted: only someone who holds it can grant it, an Administrator included."
        : $"You cannot assign the access profile '{profileName}' because it grants the permission '{Permission}', which you do not hold.";
}

/// <summary>
/// The escalation rule of the access profile model: a caller grants only what they hold. A permission is grantable when the caller holds
/// it, or when it is defined by a tool or module (not <c>lari.*</c>) and the caller is an Administrator (an Administrator already passes
/// every tool's permission check). A permission that a catalogue contributor declares grant-restricted
/// (<see cref="PermissionCatalogEntry.RestrictedGrant"/>) is the exception: only a caller that holds it can grant it, so the Administrator
/// shortcut does not apply. Host-level permissions are never part of a profile and are granted directly only by a caller that holds them.
/// </summary>
public static class AccessGrantRules
{
    /// <summary>Null when the caller may grant <paramref name="permission"/>, otherwise the reason (<see cref="GrantRefusalReasons"/>).</summary>
    public static string? RefusalReason(AccessCaller caller, string permission, PermissionCatalogSnapshot catalog)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(catalog);
        if (caller.Holds(permission))
        {
            return null;
        }

        if (catalog.IsRestrictedGrant(permission))
        {
            return GrantRefusalReasons.RestrictedGrant;
        }

        return caller.IsAdministrator && !LariPermissionCatalog.IsPlatformNamespace(permission)
            ? null
            : GrantRefusalReasons.NotHeld;
    }

    /// <summary>
    /// Whether the caller may grant the permission: the caller must not be refused by <see cref="RefusalReason"/>.
    /// </summary>
    public static bool MayGrantPermission(AccessCaller caller, string permission, PermissionCatalogSnapshot catalog)
        => RefusalReason(caller, permission, catalog) is null;

    /// <summary>The first permission of <paramref name="permissions"/> the caller may not put in a profile, with the reason, or null.</summary>
    public static GrantRefusal? FirstRefusal(AccessCaller caller, IEnumerable<string> permissions, PermissionCatalogSnapshot catalog)
    {
        foreach (var permission in permissions)
        {
            var reason = RefusalReason(caller, permission, catalog);
            if (reason is not null)
            {
                return new GrantRefusal(permission, reason);
            }
        }

        return null;
    }

    /// <summary>The first host-level permission the caller does not hold (they can only be handed on by a holder), or null.</summary>
    public static string? FirstRefusedHostPermission(AccessCaller caller, IEnumerable<string> permissions)
        => permissions.FirstOrDefault(permission => !caller.Holds(permission));
}
