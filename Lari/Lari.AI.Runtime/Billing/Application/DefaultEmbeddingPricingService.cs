using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Resolves embedding prices from the same provider catalogs used for chat
/// models, then falls back to a small checked-in table of verified prices and
/// host overrides. Unknown providers/models return <c>null</c> so tokens are
/// still tracked but cost is deferred.
/// </summary>
public sealed class DefaultEmbeddingPricingService : IEmbeddingPricingService
{
    private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, EmbeddingPricing>> _table;
    private readonly IPricingService? _livePricing;

    /// <summary>
    /// Creates the service from price overrides; live prices come from <paramref name="livePricing"/> when given.
    /// </summary>
    public DefaultEmbeddingPricingService(
        IEnumerable<EmbeddingPricing>? overrides = null,
        IPricingService? livePricing = null)
    {
        _livePricing = livePricing;
        var table = new Dictionary<string, IReadOnlyDictionary<string, EmbeddingPricing>>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in BuiltIn.GroupBy(p => p.Provider))
        {
            table[group.Key] = group.ToDictionary(
                p => p.ModelName,
                p => p,
                StringComparer.OrdinalIgnoreCase);
        }

        foreach (var overridePricing in overrides ?? [])
        {
            if (!table.TryGetValue(overridePricing.Provider, out var byModel))
            {
                byModel = new Dictionary<string, EmbeddingPricing>(StringComparer.OrdinalIgnoreCase);
                table[overridePricing.Provider] = byModel;
            }

            ((IDictionary<string, EmbeddingPricing>)byModel)[overridePricing.ModelName] = overridePricing;
        }

        _table = table;
    }

    /// <inheritdoc />
    public async Task<EmbeddingPricing?> GetPricingAsync(
        string provider,
        string modelId,
        CancellationToken cancellationToken = default)
    {
        var pricingProvider = PricingProviderAliases.TryGetValue(provider, out var pricingAlias)
            ? pricingAlias
            : provider;
        if (_livePricing is not null)
        {
            var live = await _livePricing.GetPricingAsync(pricingProvider, modelId, cancellationToken)
                .ConfigureAwait(false);
            if (live is null
                && modelId.LastIndexOf('/') is var separator and > 0)
            {
                live = await _livePricing.GetPricingAsync(
                    pricingProvider,
                    modelId[(separator + 1)..],
                    cancellationToken).ConfigureAwait(false);
            }

            if (live is not null)
            {
                return new EmbeddingPricing(provider, modelId, live.PricePer1MInput, live.Currency);
            }
        }

        var tableProvider = TableProviderAliases.TryGetValue(provider, out var tableAlias) ? tableAlias : provider;
        if (_table.TryGetValue(tableProvider, out var byModel)
            && byModel.TryGetValue(modelId, out var pricing))
        {
            return pricing;
        }

        // OpenRouter model ids are vendor-prefixed ("openai/text-embedding-3-small");
        // fall back to the bare id so the built-in table still matches.
        if (modelId.LastIndexOf('/') is var slash and > 0
            && _table.TryGetValue(tableProvider, out byModel)
            && byModel.TryGetValue(modelId[(slash + 1)..], out pricing))
        {
            return pricing;
        }

        return null;
    }

    /// <summary>
    /// Generator <see cref="Microsoft.Extensions.AI.EmbeddingGeneratorMetadata.ProviderName"/>
    /// values to the module/provider keys
    /// of the built-in table.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> PricingProviderAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["google"] = "vertex-ai",
            ["amazon"] = "amazon-bedrock"
        };

    private static readonly IReadOnlyDictionary<string, string> TableProviderAliases =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["vertex-ai"] = "google",
            ["amazon-bedrock"] = "amazon"
        };

    private static readonly EmbeddingPricing[] BuiltIn =
    [
        new("openrouter", "text-embedding-3-small", 0.02m),
        new("openrouter", "text-embedding-3-large", 0.13m),
        new("openrouter", "text-embedding-ada-002", 0.10m),
        new("openrouter", "bge-m3", 0.02m),
        new("google", "text-embedding-004", 0.025m),
        new("google", "text-embedding-005", 0.025m),
        new("google", "text-embedding-gecko@001", 0.025m)
    ];
}
