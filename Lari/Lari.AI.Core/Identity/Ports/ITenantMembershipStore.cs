using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>Stores which users belong to which tenants.</summary>
public interface ITenantMembershipStore
{
    /// <summary>Returns the membership of the user in the tenant, or <c>null</c> when there is none.</summary>
    ValueTask<TenantMembership?> GetAsync(
        string userId,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the memberships of the user. Inactive ones are included only when <paramref name="includeInactive"/> is set.
    /// </summary>
    ValueTask<IReadOnlyList<TenantMembership>> ListByUserAsync(
        string userId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the memberships of the tenant. Inactive ones are included only when <paramref name="includeInactive"/> is set.
    /// </summary>
    ValueTask<IReadOnlyList<TenantMembership>> ListByTenantAsync(
        string tenantId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts the members of one tenant without loading them. Inactive memberships are
    /// excluded unless <paramref name="includeInactive"/> is set.
    /// </summary>
    ValueTask<int> CountByTenantAsync(
        string tenantId,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Grouped member count for several tenants in one round trip (used by the tenant catalog).
    /// Every requested tenant id appears in the result (0 when it has no members); keys are the
    /// normalized (trimmed, lower-case) tenant ids.
    /// </summary>
    ValueTask<IReadOnlyDictionary<string, int>> CountByTenantsAsync(
        IReadOnlyCollection<string> tenantIds,
        bool includeInactive = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The memberships of one tenant that hold the profile (<see cref="TenantMembership.ProfileIds"/> contains
    /// <paramref name="profileId"/>), ordered by user id, at most <paramref name="take"/>. Inactive memberships are included
    /// unless <paramref name="includeInactive"/> is false: a deactivated user still references the profile. The usage panel, the
    /// delete guard and the last-administrator check read this.
    /// </summary>
    ValueTask<IReadOnlyList<TenantMembership>> ListByProfileAsync(
        string tenantId,
        string profileId,
        int take,
        bool includeInactive = true,
        CancellationToken cancellationToken = default);

    /// <summary>Counts the memberships of the tenant that hold the profile (see <see cref="ListByProfileAsync"/>).</summary>
    ValueTask<int> CountByProfileAsync(
        string tenantId,
        string profileId,
        bool includeInactive = true,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces the membership and returns the stored value.</summary>
    ValueTask<TenantMembership> UpsertAsync(
        TenantMembership membership,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the membership; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteAsync(
        string userId,
        string tenantId,
        CancellationToken cancellationToken = default);
}
