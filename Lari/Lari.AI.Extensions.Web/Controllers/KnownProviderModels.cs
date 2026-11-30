using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The chat models a provider module is known to serve, read from the provider's price list. It stands in for the live
/// model catalog while that catalog cannot be read (no credentials yet, provider offline), so a model field still shows
/// real choices instead of an empty list.
/// </summary>
internal static class KnownProviderModels
{
    // A price list registers under the provider's own name, which differs from the module name for two providers.
    private static readonly Dictionary<string, string> PriceListNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["amazon"] = "amazon-bedrock",
        ["google"] = "vertex-ai"
    };

    /// <summary>
    /// The models of one kind that <paramref name="moduleName"/> is known to serve. Chat comes from the provider's price
    /// list (<see cref="ListChatModelsAsync"/>); another kind (<c>image</c>, <c>embedding</c>, ...) comes from the entries of
    /// that kind in the bundled price catalog, unverified ones included (a model with an unknown price still exists), and
    /// <see langword="null"/> means chat.
    /// </summary>
    public static async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(
        IServiceProvider services,
        string moduleName,
        string? kind,
        CancellationToken cancellationToken)
    {
        if (kind is null or PricingKinds.Chat)
        {
            return await ListChatModelsAsync(services, moduleName, cancellationToken);
        }

        var catalog = services.GetService<IPricingCatalog>();
        if (catalog is null)
        {
            return [];
        }

        return catalog.GetEntries(moduleName)
            .Where(entry => entry.Kind.Equals(kind, StringComparison.Ordinal))
            .Select(entry => new LariModelInfo(entry.Id, entry.DisplayName, "Known model from the provider price list.", Kind: entry.Kind))
            .ToList();
    }

    /// <summary>
    /// Chat models of <paramref name="moduleName"/> with a price. An entry without an output price (an embedding model)
    /// is left out.
    /// </summary>
    public static async Task<IReadOnlyList<LariModelInfo>> ListChatModelsAsync(
        IServiceProvider services,
        string moduleName,
        CancellationToken cancellationToken)
    {
        var priceListName = PriceListNames.TryGetValue(moduleName, out var alias) ? alias : moduleName;
        var known = new List<LariModelInfo>();
        foreach (var provider in services.GetServices<IPricingProvider>()
            .Where(candidate => candidate.ProviderName.Equals(priceListName, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var pricing in await provider.GetAllPricingAsync(cancellationToken))
            {
                if (pricing.PricePer1MOutput > 0
                    && known.All(model => !model.Id.Equals(pricing.ModelName, StringComparison.OrdinalIgnoreCase)))
                {
                    known.Add(new LariModelInfo(pricing.ModelName, pricing.ModelName, "Known model from the provider price list."));
                }
            }
        }

        return known;
    }
}
