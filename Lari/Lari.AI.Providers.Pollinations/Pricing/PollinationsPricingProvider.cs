using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Pollinations.Models;

namespace Lari.AI.Providers.Pollinations.Pricing;

/// <summary>Pricing from the Pollinations model catalog (USD). Prices are queried from the catalog on every call; nothing is cached here.</summary>
/// <param name="catalog">Catalog that supplies the models and prices.</param>
public sealed class PollinationsPricingProvider(PollinationsModelCatalog catalog) : IPricingProvider
{
    /// <summary>Provider name: <c>pollinations</c>.</summary>
    public string ProviderName => "pollinations";

    /// <inheritdoc/>
    /// <remarks>Matches the model id case-insensitively among the priced models.</remarks>
    public async Task<ModelPricing?> GetPricingAsync(
        string modelId,
        CancellationToken cancellationToken = default)
        => (await GetAllPricingAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(pricing => pricing.ModelName.Equals(modelId, StringComparison.OrdinalIgnoreCase));

    /// <inheritdoc/>
    /// <remarks>Includes models with an input price and either an output price or the embeddings capability (output price then 0); currency is USD.</remarks>
    public async Task<IEnumerable<ModelPricing>> GetAllPricingAsync(
        CancellationToken cancellationToken = default)
        => (await catalog.GetModelsAsync(cancellationToken).ConfigureAwait(false))
            .Where(model => model.PricePer1MInput is not null
                && (model.PricePer1MOutput is not null
                    || model.Capabilities.HasFlag(PollinationsModelCapability.Embeddings)))
            .Select(model => new ModelPricing(
                model.Id,
                model.PricePer1MInput!.Value,
                model.PricePer1MOutput ?? 0,
                Currency: "USD"))
            .ToArray();
}
