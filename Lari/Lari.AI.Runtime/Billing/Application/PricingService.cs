using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Providers.Ports;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Lari.AI.Runtime.Billing.Application;

/// <summary>
/// Resolves the token price of a model. The order is: a host administrator's override (<see cref="IEmbeddingPricingOverrideStore"/>,
/// matched by provider and model with aliases, region and vendor prefixes ignored), then the provider's own table (operator configuration and live or
/// seeded provider data) first, then the bundled <see cref="IPricingCatalog"/> of public list prices, then
/// <c>null</c> (unknown: the caller records the cost as unknown, never as zero).
/// </summary>
public sealed class PricingService : IPricingService, IPricingSourceService
{
    private readonly IEnumerable<IPricingProvider> _providers;
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expiration, IEnumerable<ModelPricing> Pricing)> _cache = new();
    private readonly TimeSpan _cacheDuration;
    private readonly IPricingCatalog? _catalog;
    private readonly IEmbeddingPricingOverrideStore? _overrides;

    /// <summary>
    /// Creates the service from the price providers; prices are cached for <paramref name="cacheDuration"/>, default 1 hour.
    /// </summary>
    public PricingService(
        IEnumerable<IPricingProvider> providers,
        TimeSpan? cacheDuration = null,
        IPricingCatalog? catalog = null,
        BillingOptions? billingOptions = null,
        ILogger<PricingService>? logger = null,
        IEmbeddingPricingOverrideStore? overrides = null)
    {
        _overrides = overrides;
        _providers = providers;
        _cacheDuration = cacheDuration ?? TimeSpan.FromHours(1);
        _catalog = catalog;
        if (catalog is not null && logger is not null)
        {
            LogCatalogStatus(catalog, billingOptions ?? new BillingOptions(), logger);
        }
    }

    /// <inheritdoc />
    public async Task<ModelPricing?> GetPricingAsync(string provider, string modelId, CancellationToken cancellationToken = default)
        => (await ResolveAsync(provider, modelId, cancellationToken).ConfigureAwait(false))?.Pricing;

    /// <inheritdoc />
    public async Task<PricingResolution?> ResolveAsync(string provider, string modelId, CancellationToken cancellationToken = default)
    {
        if (await FindOverrideAsync(provider, modelId, cancellationToken).ConfigureAwait(false) is { } pricingOverride
            && PricingOverrideMapping.ToModelPricing(pricingOverride) is { } overridden)
        {
            return new PricingResolution(overridden, PricingSources.Override);
        }

        var table = await GetProviderTableAsync(provider, cancellationToken).ConfigureAwait(false);
        return ResolveFrom(table, provider, modelId);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, PricingResolution?>> ResolveManyAsync(
        string provider,
        IReadOnlyCollection<string> modelIds,
        CancellationToken cancellationToken = default)
    {
        var overrides = await ListOverridesAsync(cancellationToken).ConfigureAwait(false);
        // One table fetch for the whole provider, so an unreachable provider costs one attempt, not one per model.
        var table = await GetProviderTableAsync(provider, cancellationToken).ConfigureAwait(false);
        var resolutions = new Dictionary<string, PricingResolution?>(StringComparer.OrdinalIgnoreCase);
        foreach (var modelId in modelIds)
        {
            var pricingOverride = BestOverride(overrides, provider, modelId);
            resolutions[modelId] = pricingOverride is not null
                && PricingOverrideMapping.ToModelPricing(pricingOverride) is { } overridden
                ? new PricingResolution(overridden, PricingSources.Override)
                : ResolveFrom(table, provider, modelId);
        }

        return resolutions;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, PricingResolution?>> ResolveTablesAsync(
        string provider,
        IReadOnlyCollection<string> modelIds,
        CancellationToken cancellationToken = default)
    {
        var table = await GetProviderTableAsync(provider, cancellationToken).ConfigureAwait(false);
        var resolutions = new Dictionary<string, PricingResolution?>(StringComparer.OrdinalIgnoreCase);
        foreach (var modelId in modelIds) resolutions[modelId] = ResolveFrom(table, provider, modelId);
        return resolutions;
    }

    /// <inheritdoc />
    public async Task<UnitPriceResolution?> ResolveUnitPriceAsync(
        string provider,
        string modelId,
        string unit,
        CancellationToken cancellationToken = default)
    {
        var resolution = await ResolveUnitPricesAsync(provider, modelId, cancellationToken).ConfigureAwait(false);
        return resolution is not null && resolution.Prices.TryGetValue(unit, out var price)
            ? new UnitPriceResolution(price, resolution.Currency, resolution.Source)
            : null;
    }

    /// <inheritdoc />
    public async Task<UnitPricesResolution?> ResolveUnitPricesAsync(
        string provider,
        string modelId,
        CancellationToken cancellationToken = default)
    {
        if (await FindOverrideAsync(provider, modelId, cancellationToken).ConfigureAwait(false) is { } pricingOverride)
        {
            var prices = PricingOverrideMapping.Prices(pricingOverride);
            return prices.Count == 0
                ? null
                : new UnitPricesResolution(
                    prices,
                    string.IsNullOrWhiteSpace(pricingOverride.Currency) ? "USD" : pricingOverride.Currency,
                    PricingSources.Override);
        }

        if (_catalog is null || _catalog.Find(provider, modelId) is not { IsVerified: true } entry || entry.Prices.Count == 0) return null;
        var catalogKey = CatalogKey(provider) ?? provider;
        var scoped = _providers.FirstOrDefault(p => p.ProviderName.Equals(provider, StringComparison.OrdinalIgnoreCase))
            ?? _providers.FirstOrDefault(p => p.ProviderName.Equals(catalogKey, StringComparison.OrdinalIgnoreCase));
        if (scoped is IPricingCatalogScope { CatalogPricesApply: false }) return null;
        var currency = _catalog.Providers
            .FirstOrDefault(info => info.Provider.Equals(catalogKey, StringComparison.OrdinalIgnoreCase))?.Currency ?? "USD";
        return new UnitPricesResolution(entry.Prices, currency, PricingSources.Catalog);
    }

    private async Task<EmbeddingPricingOverride?> FindOverrideAsync(string provider, string modelId, CancellationToken cancellationToken)
        => BestOverride(await ListOverridesAsync(cancellationToken).ConfigureAwait(false), provider, modelId);

    /// <summary>The override that fits best: an exact model id beats a vendor-prefix-insensitive one, which beats an any-region one.</summary>
    private EmbeddingPricingOverride? BestOverride(IReadOnlyList<EmbeddingPricingOverride> overrides, string provider, string modelId)
        => overrides
            .Where(candidate => SameProvider(candidate.Provider, provider))
            .Select(candidate => (Override: candidate, Rank: PricingModelKeys.Rank(candidate.ModelName, modelId)))
            .Where(pair => pair.Rank > 0)
            .OrderByDescending(pair => pair.Rank)
            .Select(pair => pair.Override)
            .FirstOrDefault();

    private async Task<IReadOnlyList<EmbeddingPricingOverride>> ListOverridesAsync(CancellationToken cancellationToken)
        => _overrides is null ? [] : await _overrides.ListAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>The same provider: equal names, or the same catalog key (a key or alias, case-insensitive).</summary>
    private bool SameProvider(string left, string right) => PricingProviderMatch.Same(_catalog, left, right);

    private string? CatalogKey(string provider)
        => PricingProviderMatch.CatalogKey(_catalog!, provider);

    private PricingResolution? ResolveFrom(IReadOnlyList<ModelPricing>? table, string provider, string modelId)
    {
        var live = table?.FirstOrDefault(p => p.ModelName.Equals(modelId, StringComparison.OrdinalIgnoreCase));
        if (_catalog is null) return live is null ? null : new PricingResolution(live, PricingSources.Provider);

        // A provider scoped to a region the catalog does not describe never inherits the baseline rate.
        var catalogKey = _catalog.Providers
            .FirstOrDefault(info => info.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)
                || info.Aliases.Contains(provider, StringComparer.OrdinalIgnoreCase))?.Provider ?? provider;
        var scoped = _providers.FirstOrDefault(p => p.ProviderName.Equals(provider, StringComparison.OrdinalIgnoreCase))
            ?? _providers.FirstOrDefault(p => p.ProviderName.Equals(catalogKey, StringComparison.OrdinalIgnoreCase));
        var catalogApplies = scoped is not IPricingCatalogScope { CatalogPricesApply: false };
        var fromCatalog = catalogApplies ? _catalog.GetModelPricing(provider, modelId) : null;
        if (live is not null)
        {
            // The provider's own table carries the standard rate only; the service tier prices (priority, flex) come from the
            // catalog row of the same model, when it has one and describes this provider's region.
            return new PricingResolution(
                catalogApplies && live.ServiceTierPrices is null && CatalogTierPrices(live, provider, modelId, fromCatalog) is { } tierPrices
                    ? live with { ServiceTierPrices = tierPrices }
                    : live,
                PricingSources.Provider);
        }

        return fromCatalog is not null ? new PricingResolution(fromCatalog, PricingSources.Catalog) : null;
    }

    /// <summary>
    /// The catalog's service tier prices that belong to a provider table row: those of the row's own catalog entry, or, for a geographic
    /// inference profile (<c>us.</c>, <c>eu.</c>, ...), those of the bare model id, which the catalog prices at the in-region rate. They are used
    /// only when the row's standard rates equal the catalog's, so a tier price is never combined with a different base price.
    /// </summary>
    private IReadOnlyDictionary<string, ModelPricing>? CatalogTierPrices(ModelPricing live, string provider, string modelId, ModelPricing? exact)
    {
        var candidate = exact?.ServiceTierPrices is not null
            ? exact
            : PricingModelKeys.WithoutGeographicPrefix(modelId) is { } bare && _catalog is not null ? _catalog.GetModelPricing(provider, bare) : null;
        return candidate?.ServiceTierPrices is { } tiers
            && candidate.PricePer1MInput == live.PricePer1MInput
            && candidate.PricePer1MOutput == live.PricePer1MOutput
                ? tiers
                : null;
    }

    /// <summary>The provider's own price table (cached), or <c>null</c> when it has none or cannot be read and nothing is cached.</summary>
    private async Task<IReadOnlyList<ModelPricing>?> GetProviderTableAsync(string provider, CancellationToken cancellationToken)
    {
        var pricingProvider = _providers.FirstOrDefault(p => p.ProviderName.Equals(provider, StringComparison.OrdinalIgnoreCase));
        if (pricingProvider == null) return null;

        if (_cache.TryGetValue(provider, out var entry) && entry.Expiration > DateTimeOffset.UtcNow)
        {
            return AsList(entry.Pricing);
        }

        try
        {
            var allPricing = await pricingProvider.GetAllPricingAsync(cancellationToken);
            var pricingList = allPricing.ToList();
            _cache[provider] = (DateTimeOffset.UtcNow.Add(_cacheDuration), pricingList);

            return pricingList;
        }
        catch
        {
            return _cache.TryGetValue(provider, out var staleEntry) ? AsList(staleEntry.Pricing) : null;
        }
    }

    // The cache stores lists; this only guards the type, it never copies them.
    private static IReadOnlyList<ModelPricing> AsList(IEnumerable<ModelPricing> pricing)
        => pricing as IReadOnlyList<ModelPricing> ?? pricing.ToList();

    private static void LogCatalogStatus(IPricingCatalog catalog, BillingOptions options, ILogger logger)
    {
        var status = catalog.GetStatus(DateOnly.FromDateTime(DateTime.UtcNow), options.CatalogStaleAfterDays);
        if (status.IsStale)
        {
            logger.LogWarning(
                "The bundled pricing catalog is {AgeDays} days old (oldest provider file as of {OldestAsOf}, limit {StaleAfterDays} days). Prices are public list prices and may be outdated; update the package or set operator overrides.",
                status.OldestAgeDays, status.OldestAsOf, status.StaleAfterDays);
        }
        else
        {
            logger.LogInformation(
                "Bundled pricing catalog loaded: {Providers} providers, oldest file as of {OldestAsOf}, newest as of {NewestAsOf}.",
                status.Providers.Count, status.OldestAsOf, status.NewestAsOf);
        }
    }
}
