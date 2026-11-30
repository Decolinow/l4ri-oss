using Lari.AI.Distribution.Domain;

namespace Lari.AI.Distribution.Ports;

/// <summary>
/// Tenant-scoped, admin-editable binding store.
/// </summary>
public interface IDistributionTenantBindingStore
{
    /// <summary>Gets the target binding of a tenant for a capability.</summary>
    /// <param name="tenantId">The tenant.</param>
    /// <param name="capability">The capability.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The binding, or <see langword="null"/> when the tenant has none for that capability.</returns>
    ValueTask<DistributionTenantBinding?> GetAsync(
        string tenantId, string capability, CancellationToken cancellationToken = default);

    /// <summary>
    /// Backs the reverse tenant/target cross-check on QueryControlPlane: which tenants are currently bound
    /// to <paramref name="targetName"/> for <paramref name="capability"/>.
    /// </summary>
    ValueTask<IReadOnlyList<DistributionTenantBinding>> ListByTargetAsync(
        string targetName, string capability, CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces the binding of a (tenant, capability) pair.</summary>
    /// <param name="binding">The binding to store.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the binding is stored.</returns>
    ValueTask UpsertAsync(
        DistributionTenantBinding binding, CancellationToken cancellationToken = default);
}
