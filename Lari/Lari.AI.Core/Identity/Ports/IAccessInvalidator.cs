namespace Lari.AI.Core.Identity.Ports;

/// <summary>Why the access of a tenant was invalidated (the label of the invalidation metric).</summary>
public static class AccessInvalidationReasons
{
    /// <summary>The access profile changed.</summary>
    public const string Profile = "profile";
    /// <summary>The tenant membership changed.</summary>
    public const string Membership = "membership";
    /// <summary>The account changed.</summary>
    public const string Account = "account";
    /// <summary>The tenant changed.</summary>
    public const string Tenant = "tenant";
}

/// <summary>
/// Tells every cache of effective access that anything the access of any user of the tenant depends on changed (a profile definition, a
/// membership, an account, the tenant itself). One call per tenant is the whole mechanism; there is no per-user list. The default
/// implementation does nothing, because without a cache the next request reads the stores. A cache layer replaces it.
/// </summary>
public interface IAccessInvalidator
{
    /// <summary>Drops every cached access of the tenant, for the given <paramref name="reason"/>.</summary>
    ValueTask InvalidateTenantAsync(string tenantId, string reason, CancellationToken cancellationToken = default);

    /// <summary>
    /// The second invalidation of a write (after the store committed): it kills whatever a racing reader cached from the old data between
    /// the first invalidation and the commit. It must not throw for a cache failure: the change is already written, so failing the
    /// request would report a committed change as failed. A cache that cannot take it counts and logs it. Defaults to
    /// <see cref="InvalidateTenantAsync"/>.
    /// </summary>
    ValueTask InvalidateAfterWriteAsync(string tenantId, string reason, CancellationToken cancellationToken = default)
        => InvalidateTenantAsync(tenantId, reason, cancellationToken);
}
