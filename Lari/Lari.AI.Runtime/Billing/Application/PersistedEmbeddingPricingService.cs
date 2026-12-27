using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Decorates an <see cref="IEmbeddingPricingService"/> (the built-in table
/// plus config-bound overrides) with a live <see cref="IEmbeddingPricingOverrideStore"/>
/// lookup, so overrides created/edited through
/// <c>EmbeddingPricingOverridesAdminController</c> take effect immediately
/// without restarting the host.
/// Store entries win over the decorated service on a matching provider/model.
/// </summary>
public sealed class PersistedEmbeddingPricingService : IEmbeddingPricingService
{
    private readonly IEmbeddingPricingService _inner;
    private readonly IEmbeddingPricingOverrideStore _overrides;

    private readonly IPricingCatalog? _catalog;

    /// <param name="catalog">
    /// The catalog whose provider keys and aliases decide that an override saved under an alias (for example <c>aws</c>) applies to a call
    /// made by its provider (<c>bedrock</c>), the same rule the chat price resolver uses. Without it only equal names match.
    /// </param>
    public PersistedEmbeddingPricingService(
        IEmbeddingPricingService inner,
        IEmbeddingPricingOverrideStore overrides,
        IPricingCatalog? catalog = null)
    {
        _inner = inner;
        _overrides = overrides;
        _catalog = catalog;
    }

    /// <inheritdoc />
    public async Task<EmbeddingPricing?> GetPricingAsync(
        string provider,
        string modelId,
        CancellationToken cancellationToken = default)
    {
        var overrides = await _overrides.ListAsync(cancellationToken).ConfigureAwait(false);
        var match = Match(overrides, provider, modelId)
            ?? (PricingProviderMatch.AliasTarget(_catalog, provider, modelId) is { } entryId ? Match(overrides, provider, entryId) : null);
        if (match is not null)
        {
            return new EmbeddingPricing(match.Provider, match.ModelName, match.PricePer1M, match.Currency);
        }

        return await _inner.GetPricingAsync(provider, modelId, cancellationToken).ConfigureAwait(false);
    }

    private EmbeddingPricingOverride? Match(IReadOnlyList<EmbeddingPricingOverride> overrides, string provider, string modelId)
        => overrides
            .Where(pricingOverride => PricingProviderMatch.Same(_catalog, pricingOverride.Provider, provider)
                && PricingOverrideMapping.KindOf(pricingOverride) is Lari.AI.Core.Billing.Catalog.PricingKinds.Embedding
                    or Lari.AI.Core.Billing.Catalog.PricingKinds.Chat)
            .OrderByDescending(pricingOverride => PricingModelKeys.Rank(pricingOverride.ModelName, modelId))
            .FirstOrDefault(pricingOverride => PricingModelKeys.Matches(pricingOverride.ModelName, modelId));
}
