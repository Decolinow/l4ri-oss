using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>Resolves the price of a chat model.</summary>
public interface IPricingService
{
    /// <summary>Returns the price of the model, or <c>null</c> when it is unknown.</summary>
    Task<ModelPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default);
}
