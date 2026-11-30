using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Tenant-scoped store for <see cref="RagPolicy"/> templates. Patterns follow
/// <see cref="IRagCatalogStore"/>.
/// </summary>
public interface IRagPolicyStore
{
    /// <summary>Returns the policy, or <c>null</c> when the tenant has none with that id.</summary>
    ValueTask<RagPolicy?> GetAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the policies of the tenant.</summary>
    ValueTask<IReadOnlyList<RagPolicy>> ListAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a policy.</summary>
    ValueTask UpsertAsync(
        RagPolicy policy,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the policy; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);
}
