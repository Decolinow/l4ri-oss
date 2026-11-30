using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Providers.Ports;

/// <summary>Supplies the prices of the models of one provider.</summary>
public interface IPricingProvider
{
    /// <summary>Name of the provider.</summary>
    string ProviderName { get; }

    /// <summary>Returns the price of the model, or <c>null</c> when it is unknown.</summary>
    Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default);

    /// <summary>Returns the prices of every model the provider knows.</summary>
    Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default);
}
