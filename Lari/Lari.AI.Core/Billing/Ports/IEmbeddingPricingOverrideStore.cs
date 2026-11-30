using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// Host-global (not tenant-scoped) CRUD store for embedding pricing
/// overrides, so a host can change pricing without editing
/// <c>EmbeddingPricing:Overrides</c> config or restarting.
/// </summary>
public interface IEmbeddingPricingOverrideStore
{
    /// <summary>Returns the override, or <c>null</c>.</summary>
    Task<EmbeddingPricingOverride?> GetAsync(
        Guid id,
        CancellationToken cancellationToken = default);

    /// <summary>Lists all overrides.</summary>
    Task<IReadOnlyList<EmbeddingPricingOverride>> ListAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces an override.</summary>
    Task UpsertAsync(
        EmbeddingPricingOverride pricingOverride,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the override; <c>false</c> when there was none.</summary>
    Task<bool> DeleteAsync(
        Guid id,
        CancellationToken cancellationToken = default);
}
