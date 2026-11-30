namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// Authorization of a global user inside one tenant. The access profiles a user holds are kept here instead
/// of on the global identity so they can differ between tenants.
/// <para>
/// <see cref="ProfileIds"/> is the single source of truth for "which profiles does this user hold in this
/// tenant". <see cref="Roles"/> is no longer written (always empty: role claims are derived from the built-in
/// profiles). <see cref="Permissions"/> holds the direct host-level grants only
/// (<see cref="LariPermissions.HostLevel"/>); every other permission comes from a profile.
/// </para>
/// </summary>
public sealed record TenantMembership(
    string UserId,
    string TenantId,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Permissions,
    bool IsActive,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>Ids of the access profiles the user holds in the tenant (built-in ids and <c>apf_</c> ids), at most 10.</summary>
    public IReadOnlyList<string> ProfileIds
    {
        get => field ?? [];
        init;
    }
}
