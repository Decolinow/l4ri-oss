using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;

namespace Lari.AI.Runtime.Identity.Authorization;

/// <summary>
/// The source of truth of <see cref="IEffectiveAccessResolver"/>: reads the account, the membership and the profile definitions from the
/// stores on every call. A cache layer (a decorator over this class, plus store decorators that call <see cref="IAccessInvalidator"/>) can be
/// added later without any caller changing; until then every request reads the stores, so a change applies on the next request.
/// </summary>
/// <remarks>
/// Rules (section 3.4 of the design): the account and the membership must exist and be active; the membership's profile ids resolve against
/// the built-in definitions and the tenant's custom ones; an id that no longer resolves contributes nothing and is counted by
/// <c>lari.access.unknown_profile</c>; permissions are the union of the profiles' permissions plus the membership's host-level grants (any
/// other id stored in <see cref="TenantMembership.Permissions"/> is ignored); roles are the names of the resolved built-in profiles only,
/// so a custom profile can never emit a role claim.
/// </remarks>
public sealed class StoreEffectiveAccessResolver : IEffectiveAccessResolver
{
    private readonly IUserAccessStore _users;
    private readonly ITenantMembershipStore _memberships;
    private readonly IAccessProfileStore _profiles;

    /// <summary>Creates the resolver; stores that are not given are in-memory ones.</summary>
    public StoreEffectiveAccessResolver(
        IUserAccessStore? users = null,
        ITenantMembershipStore? memberships = null,
        IAccessProfileStore? profiles = null)
    {
        _users = users ?? new InMemoryUserAccessStore();
        _memberships = memberships ?? new InMemoryTenantMembershipStore();
        _profiles = profiles ?? new InMemoryAccessProfileStore();
    }

    /// <inheritdoc />
    public async ValueTask<EffectiveAccess?> ResolveAsync(
        string tenantId,
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        var tenant = tenantId.Trim().ToLowerInvariant();
        var account = await _users.GetByIdAsync(tenant, userId, cancellationToken);
        if (account is null || !account.Profile.IsActive)
        {
            return null;
        }

        var membership = await _memberships.GetAsync(account.Profile.UserId, tenant, cancellationToken);
        if (membership is not { IsActive: true })
        {
            return null;
        }

        var ids = membership.ProfileIds
            .Select(AccessProfileRules.NormalizeId)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        Dictionary<string, AccessProfile>? custom = null;
        if (ids.Any(id => BuiltInAccessProfiles.Find(id) is null))
        {
            custom = (await _profiles.ListAsync(tenant, cancellationToken)).ToDictionary(profile => profile.Id, StringComparer.Ordinal);
        }

        var resolved = new List<AccessProfile>(ids.Length);
        foreach (var id in ids)
        {
            var profile = BuiltInAccessProfiles.Find(id);
            if (profile is null && custom is not null && custom.TryGetValue(id, out var definition))
            {
                profile = definition;
            }

            if (profile is null)
            {
                LariDiagnostics.AccessUnknownProfileCounter.Add(1);
                continue;
            }

            resolved.Add(profile);
        }

        var permissions = resolved
            .SelectMany(profile => profile.Permissions)
            .Concat(membership.Permissions.Where(LariPermissionCatalog.IsHostLevel).Select(permission => permission.Trim().ToLowerInvariant()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var roles = resolved.Where(profile => profile.BuiltIn).Select(profile => profile.Name).ToArray();

        return new EffectiveAccess(
            account.Profile.UserId,
            tenant,
            account.Profile.Email,
            account.Profile.DisplayName,
            account.Profile.UserName,
            resolved.Select(profile => profile.Id).ToArray(),
            resolved.Select(profile => new AccessProfileReference(profile.Id, profile.Name, profile.BuiltIn)).ToArray(),
            roles,
            permissions);
    }
}
