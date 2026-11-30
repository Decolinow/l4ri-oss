namespace Lari.AI.Core.Identity.Domain;

/// <summary>A profile as shown next to a user: id, name and whether it is built in.</summary>
public sealed record AccessProfileReference(string Id, string Name, bool BuiltIn);

/// <summary>
/// What a user may do in a tenant right now, computed by <see cref="Ports.IEffectiveAccessResolver"/> from the account, the membership
/// and the profile definitions. Permissions are the union of the permissions of the resolved profiles plus the membership's host-level
/// grants; roles are the names of the resolved built-in profiles; <see cref="ProfileIds"/> lists every resolved profile (built-in and custom).
/// </summary>
public sealed record EffectiveAccess(
    string UserId,
    string TenantId,
    string Email,
    string DisplayName,
    string UserName,
    IReadOnlyList<string> ProfileIds,
    IReadOnlyList<AccessProfileReference> Profiles,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Permissions)
{
    /// <summary>True when the resolved roles include the Administrator role.</summary>
    public bool IsAdministrator => Roles.Contains(LariRoles.Administrator, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the user holds <paramref name="permission"/> (case-insensitive).</summary>
    public bool Holds(string permission)
        => Permissions.Contains(permission, StringComparer.OrdinalIgnoreCase);
}
