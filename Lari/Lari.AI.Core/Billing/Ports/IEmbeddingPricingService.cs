using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// Resolves the per-1M-token price for an embedding model. Returns
/// <c>null</c> when the provider/model is unknown: usage tokens are still
/// recorded, but cost stays unassigned.
/// </summary>
public interface IEmbeddingPricingService
{
    /// <summary>Returns the embedding price of the model, or <c>null</c> when it is unknown.</summary>
    Task<EmbeddingPricing?> GetPricingAsync(
        string provider,
        string modelId,
        CancellationToken cancellationToken = default);
}
