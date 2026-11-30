using Lari.AI.Core.Modules.Domain;

namespace Lari.AI.Core.Modules.Ports;

/// <summary>
/// CRUD for per-tenant storage-provider preferences. Consulted by
/// <c>StorageUsageResolver</c> before the host binding, so
/// a tenant can pick a different provider for a usage than the host default
/// without a host config change.
/// </summary>
public interface IStoragePreferenceStore
{
    /// <summary>The tenant's override for <paramref name="usage"/>, or <c>null</c> when unset.</summary>
    ValueTask<StoragePreferenceRecord?> GetAsync(
        string tenantId,
        string usage,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the storage preferences of the tenant.</summary>
    ValueTask<IReadOnlyList<StoragePreferenceRecord>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a preference.</summary>
    ValueTask UpsertAsync(
        StoragePreferenceRecord record,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the override, if any. Returns whether a record was removed.</summary>
    ValueTask<bool> DeleteAsync(
        string tenantId,
        string usage,
        CancellationToken cancellationToken = default);
}
