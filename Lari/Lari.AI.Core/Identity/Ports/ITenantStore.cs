using Lari.AI.Core.Identity.Domain;

namespace Lari.AI.Core.Identity.Ports;

/// <summary>Stores the tenants.</summary>
public interface ITenantStore
{
    /// <summary>Returns the tenant, or <c>null</c> when there is none.</summary>
    ValueTask<Tenant?> GetAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the tenants. Deleted ones are included only when <paramref name="includeDeleted"/> is set.
    /// </summary>
    ValueTask<IReadOnlyList<Tenant>> ListAsync(
        bool includeDeleted = false,
        CancellationToken cancellationToken = default);

    /// <summary>Creates the tenant and returns the stored value.</summary>
    ValueTask<Tenant> CreateAsync(
        Tenant tenant,
        CancellationToken cancellationToken = default);

    /// <summary>Updates the tenant and returns the stored value.</summary>
    ValueTask<Tenant> UpdateAsync(
        Tenant tenant,
        CancellationToken cancellationToken = default);

    /// <summary>Marks the tenant as deleted; <c>false</c> when there was none.</summary>
    ValueTask<bool> SoftDeleteAsync(
        string tenantId,
        CancellationToken cancellationToken = default);
}
