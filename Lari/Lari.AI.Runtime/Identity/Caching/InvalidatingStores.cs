using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;

namespace Lari.AI.Runtime.Identity.Caching;

/// <summary>
/// Marks a store that only adds access invalidation around the store it wraps, so code that classifies the host's persistence by the
/// registered store type (the status page, the module catalogue) looks through it.
/// </summary>
public interface IInvalidatingStoreDecorator
{
    /// <summary>The store that does the work.</summary>
    object InnerStore { get; }
}

/// <summary>
/// Invalidates the tenant's access cache around every write of a membership: before the write (kills what was cached before), and after it
/// (kills what a racing reader cached from the old data between the first call and the commit). Covers every writer at the store boundary,
/// so a host, a sample or a controller that writes a membership cannot forget.
/// </summary>
public sealed class InvalidatingTenantMembershipStore(ITenantMembershipStore inner, IAccessInvalidator invalidator)
    : ITenantMembershipStore, IInvalidatingStoreDecorator
{
    /// <inheritdoc />
    public object InnerStore => inner;

    /// <inheritdoc />
    public ValueTask<TenantMembership?> GetAsync(string userId, string tenantId, CancellationToken cancellationToken = default)
        => inner.GetAsync(userId, tenantId, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<TenantMembership>> ListByUserAsync(string userId, bool includeInactive = false, CancellationToken cancellationToken = default)
        => inner.ListByUserAsync(userId, includeInactive, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<TenantMembership>> ListByTenantAsync(string tenantId, bool includeInactive = false, CancellationToken cancellationToken = default)
        => inner.ListByTenantAsync(tenantId, includeInactive, cancellationToken);

    /// <inheritdoc />
    public ValueTask<int> CountByTenantAsync(string tenantId, bool includeInactive = false, CancellationToken cancellationToken = default)
        => inner.CountByTenantAsync(tenantId, includeInactive, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyDictionary<string, int>> CountByTenantsAsync(IReadOnlyCollection<string> tenantIds, bool includeInactive = false, CancellationToken cancellationToken = default)
        => inner.CountByTenantsAsync(tenantIds, includeInactive, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<TenantMembership>> ListByProfileAsync(string tenantId, string profileId, int take, bool includeInactive = true, CancellationToken cancellationToken = default)
        => inner.ListByProfileAsync(tenantId, profileId, take, includeInactive, cancellationToken);

    /// <inheritdoc />
    public ValueTask<int> CountByProfileAsync(string tenantId, string profileId, bool includeInactive = true, CancellationToken cancellationToken = default)
        => inner.CountByProfileAsync(tenantId, profileId, includeInactive, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<TenantMembership> UpsertAsync(TenantMembership membership, CancellationToken cancellationToken = default)
    {
        await invalidator.InvalidateTenantAsync(membership.TenantId, AccessInvalidationReasons.Membership, cancellationToken);
        try
        {
            return await inner.UpsertAsync(membership, cancellationToken);
        }
        finally
        {
            await invalidator.InvalidateAfterWriteAsync(membership.TenantId, AccessInvalidationReasons.Membership, CancellationToken.None);
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string userId, string tenantId, CancellationToken cancellationToken = default)
    {
        await invalidator.InvalidateTenantAsync(tenantId, AccessInvalidationReasons.Membership, cancellationToken);
        try
        {
            return await inner.DeleteAsync(userId, tenantId, cancellationToken);
        }
        finally
        {
            await invalidator.InvalidateAfterWriteAsync(tenantId, AccessInvalidationReasons.Membership, CancellationToken.None);
        }
    }
}

/// <summary>
/// Invalidates the tenant's access cache around a write of an account that changes what the cache holds (active flag, e-mail, user name,
/// display name or a new account). A write of a password hash, MFA material or an external login changes none of that, so a sign-in does not
/// flush the tenant's cache; the decision reads the stored account first (one read per account write).
/// </summary>
public sealed class InvalidatingUserAccessStore(IUserAccessStore inner, IAccessInvalidator invalidator)
    : IUserAccessStore, IInvalidatingStoreDecorator
{
    /// <inheritdoc />
    public object InnerStore => inner;

    /// <inheritdoc />
    public ValueTask<bool> AnyAsync(string tenantId, CancellationToken cancellationToken = default)
        => inner.AnyAsync(tenantId, cancellationToken);

    /// <inheritdoc />
    public ValueTask<UserAccessAccount?> GetByIdAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
        => inner.GetByIdAsync(tenantId, userId, cancellationToken);

    /// <inheritdoc />
    public ValueTask<UserAccessAccount?> GetByEmailAsync(string tenantId, string email, CancellationToken cancellationToken = default)
        => inner.GetByEmailAsync(tenantId, email, cancellationToken);

    /// <inheritdoc />
    public ValueTask<UserAccessAccount?> GetByUserNameAsync(string tenantId, string userName, CancellationToken cancellationToken = default)
        => inner.GetByUserNameAsync(tenantId, userName, cancellationToken);

    /// <inheritdoc />
    public ValueTask<UserAccessAccount?> GetByExternalLoginAsync(string tenantId, string provider, string subject, CancellationToken cancellationToken = default)
        => inner.GetByExternalLoginAsync(tenantId, provider, subject, cancellationToken);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<UserAccessProfile>> ListProfilesAsync(string tenantId, CancellationToken cancellationToken = default)
        => inner.ListProfilesAsync(tenantId, cancellationToken);

    /// <inheritdoc />
    public async ValueTask UpsertAsync(UserAccessAccount account, CancellationToken cancellationToken = default)
    {
        var tenant = account.Profile.TenantId;
        var existing = await inner.GetByIdAsync(tenant, account.Profile.UserId, cancellationToken);
        if (existing is not null && !AccessRelevantChange(existing.Profile, account.Profile))
        {
            await inner.UpsertAsync(account, cancellationToken);
            return;
        }

        await invalidator.InvalidateTenantAsync(tenant, AccessInvalidationReasons.Account, cancellationToken);
        try
        {
            await inner.UpsertAsync(account, cancellationToken);
        }
        finally
        {
            await invalidator.InvalidateAfterWriteAsync(tenant, AccessInvalidationReasons.Account, CancellationToken.None);
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> SetActiveAsync(string tenantId, string userId, bool isActive, DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
    {
        await invalidator.InvalidateTenantAsync(tenantId, AccessInvalidationReasons.Account, cancellationToken);
        try
        {
            return await inner.SetActiveAsync(tenantId, userId, isActive, updatedAt, cancellationToken);
        }
        finally
        {
            await invalidator.InvalidateAfterWriteAsync(tenantId, AccessInvalidationReasons.Account, CancellationToken.None);
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
    {
        await invalidator.InvalidateTenantAsync(tenantId, AccessInvalidationReasons.Account, cancellationToken);
        try
        {
            return await inner.DeleteAsync(tenantId, userId, cancellationToken);
        }
        finally
        {
            await invalidator.InvalidateAfterWriteAsync(tenantId, AccessInvalidationReasons.Account, CancellationToken.None);
        }
    }

    private static bool AccessRelevantChange(UserAccessProfile before, UserAccessProfile after)
        => before.IsActive != after.IsActive
            || !string.Equals(before.Email, after.Email, StringComparison.Ordinal)
            || !string.Equals(before.UserName, after.UserName, StringComparison.Ordinal)
            || !string.Equals(before.DisplayName, after.DisplayName, StringComparison.Ordinal);
}

/// <summary>Invalidates the tenant's access cache around every write of a custom access profile (create, replace, delete).</summary>
public sealed class InvalidatingAccessProfileStore(IAccessProfileStore inner, IAccessInvalidator invalidator)
    : IAccessProfileStore, IInvalidatingStoreDecorator
{
    /// <inheritdoc />
    public object InnerStore => inner;

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<AccessProfile>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
        => inner.ListAsync(tenantId, cancellationToken);

    /// <inheritdoc />
    public ValueTask<AccessProfile?> GetAsync(string tenantId, string id, CancellationToken cancellationToken = default)
        => inner.GetAsync(tenantId, id, cancellationToken);

    /// <inheritdoc />
    public ValueTask<int> CountAsync(string tenantId, CancellationToken cancellationToken = default)
        => inner.CountAsync(tenantId, cancellationToken);

    /// <inheritdoc />
    public async ValueTask<AccessProfileWriteResult> CreateAsync(AccessProfile profile, CancellationToken cancellationToken = default)
    {
        await invalidator.InvalidateTenantAsync(profile.TenantId, AccessInvalidationReasons.Profile, cancellationToken);
        try
        {
            return await inner.CreateAsync(profile, cancellationToken);
        }
        finally
        {
            await invalidator.InvalidateAfterWriteAsync(profile.TenantId, AccessInvalidationReasons.Profile, CancellationToken.None);
        }
    }

    /// <inheritdoc />
    public async ValueTask<AccessProfileWriteResult> ReplaceAsync(AccessProfile profile, long expectedVersion, CancellationToken cancellationToken = default)
    {
        await invalidator.InvalidateTenantAsync(profile.TenantId, AccessInvalidationReasons.Profile, cancellationToken);
        try
        {
            return await inner.ReplaceAsync(profile, expectedVersion, cancellationToken);
        }
        finally
        {
            await invalidator.InvalidateAfterWriteAsync(profile.TenantId, AccessInvalidationReasons.Profile, CancellationToken.None);
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteAsync(string tenantId, string id, CancellationToken cancellationToken = default)
    {
        await invalidator.InvalidateTenantAsync(tenantId, AccessInvalidationReasons.Profile, cancellationToken);
        try
        {
            return await inner.DeleteAsync(tenantId, id, cancellationToken);
        }
        finally
        {
            await invalidator.InvalidateAfterWriteAsync(tenantId, AccessInvalidationReasons.Profile, CancellationToken.None);
        }
    }
}
