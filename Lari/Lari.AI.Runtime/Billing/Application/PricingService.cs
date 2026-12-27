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
public sealed class PricingService : IPricingService, IPricingSourceService, IPricingTableSource, IPricingOverrideCache
{
    private readonly IEnumerable<IPricingProvider> _providers;
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expiration, IEnumerable<ModelPricing> Pricing)> _cache = new();
    private readonly TimeSpan _cacheDuration;
    private readonly IPricingCatalog? _catalog;
    private readonly IEmbeddingPricingOverrideStore? _overrides;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failedUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _fetchGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _failureBackoff;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PricingService>? _logger;
    private readonly TimeSpan _overridesCacheDuration;
    private (DateTimeOffset Expiration, IReadOnlyList<EmbeddingPricingOverride> Overrides)? _overridesCache;
    private int _overridesVersion;

    private static readonly System.Diagnostics.Metrics.Counter<long> TableFetchFailures =
        new System.Diagnostics.Metrics.Meter(LariDiagnostics.ServiceName).CreateCounter<long>(
            "lari.pricing.table_fetch_failures",
            description: "Failed fetches of a provider's live price table, by provider.");

    /// <summary>
    /// Creates the service from the price providers; prices are cached for <paramref name="cacheDuration"/>, default 1 hour.
    /// A failed fetch of a provider's table is remembered for <paramref name="failureBackoff"/> (default 2 minutes) before the
    /// provider is asked again.
    /// </summary>
    public PricingService(
        IEnumerable<IPricingProvider> providers,
        TimeSpan? cacheDuration = null,
        IPricingCatalog? catalog = null,
        BillingOptions? billingOptions = null,
        ILogger<PricingService>? logger = null,
        IEmbeddingPricingOverrideStore? overrides = null,
        TimeSpan? failureBackoff = null,
        TimeProvider? timeProvider = null,
        TimeSpan? overridesCacheDuration = null)
    {
        _overrides = overrides;
        _overridesCacheDuration = overridesCacheDuration
            ?? (billingOptions is null ? TimeSpan.Zero : TimeSpan.FromSeconds(billingOptions.PricingOverridesCacheSeconds));
        _logger = logger;
        _failureBackoff = failureBackoff ?? TimeSpan.FromMinutes(2);
        _timeProvider = timeProvider ?? TimeProvider.System;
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
    public Task<UnitPricesResolution?> ResolveUnitPricesAsync(
        string provider,
        string modelId,
        CancellationToken cancellationToken = default)
        => ResolveUnitPricesAsync(provider, modelId, variant: null, cancellationToken);

    /// <inheritdoc />
    public async Task<UnitPricesResolution?> ResolveUnitPricesAsync(
        string provider,
        string modelId,
        string? variant,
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
        if (MediaVariants.Select(entry.Variants, variant) is { } chosen)
        {
            return new UnitPricesResolution(MediaVariants.Apply(entry.Kind, entry.Prices, chosen), currency, PricingSources.Catalog, chosen.Name);
        }

        return new UnitPricesResolution(entry.Prices, currency, PricingSources.Catalog);
    }

    private async Task<EmbeddingPricingOverride?> FindOverrideAsync(string provider, string modelId, CancellationToken cancellationToken)
        => BestOverride(await ListOverridesAsync(cancellationToken).ConfigureAwait(false), provider, modelId);

    /// <summary>The override that fits best: an exact model id beats a vendor-prefix-insensitive one, which beats an any-region one.</summary>
    private EmbeddingPricingOverride? BestOverride(IReadOnlyList<EmbeddingPricingOverride> overrides, string provider, string modelId)
        => BestNamedOverride(overrides, provider, modelId)
            ?? (PricingProviderMatch.AliasTarget(_catalog, provider, modelId) is { } entryId
                ? BestNamedOverride(overrides, provider, entryId)
                : null);

    private EmbeddingPricingOverride? BestNamedOverride(IReadOnlyList<EmbeddingPricingOverride> overrides, string provider, string modelId)
        => overrides
            .Where(candidate => SameProvider(candidate.Provider, provider))
            .Select(candidate => (Override: candidate, Rank: PricingModelKeys.Rank(candidate.ModelName, modelId)))
            .Where(pair => pair.Rank > 0)
            .OrderByDescending(pair => pair.Rank)
            .Select(pair => pair.Override)
            .FirstOrDefault();

    /// <summary>
    /// The overrides, read from the store at most once per cache duration (30 seconds in a host, from <see cref="BillingOptions.PricingOverridesCacheSeconds"/>) instead of on every price resolution.
    /// A change made through this process calls <see cref="Invalidate"/>; a change made by another process shows up when the copy expires.
    /// </summary>
    private async Task<IReadOnlyList<EmbeddingPricingOverride>> ListOverridesAsync(CancellationToken cancellationToken)
    {
        if (_overrides is null) return [];
        var now = _timeProvider.GetUtcNow();
        if (_overridesCache is { } cached && cached.Expiration > now) return cached.Overrides;

        var version = Volatile.Read(ref _overridesVersion);
        var loaded = await _overrides.ListAsync(cancellationToken).ConfigureAwait(false);
        // A copy read before an invalidation is not stored: it may predate the change.
        if (_overridesCacheDuration > TimeSpan.Zero && version == Volatile.Read(ref _overridesVersion))
        {
            _overridesCache = (now + _overridesCacheDuration, loaded);
        }

        return loaded;
    }

    /// <inheritdoc />
    public void Invalidate()
    {
        Interlocked.Increment(ref _overridesVersion);
        _overridesCache = null;
    }

    /// <summary>The same provider: equal names, or the same catalog key (a key or alias, case-insensitive).</summary>
    /// <summary>False when any rate of the row, of one of its tiers or of one of its service tier prices is negative.</summary>
    private static bool HasNoNegativeRate(ModelPricing item)
        => item.PricePer1MInput >= 0 && item.PricePer1MOutput >= 0
            && (item.PricePer1MCacheRead ?? 0m) >= 0 && (item.PricePer1MCacheWrite ?? 0m) >= 0 && (item.PricePer1MCacheWrite1h ?? 0m) >= 0
            && (item.Tiers ?? []).All(tier => tier.PricePer1MInput >= 0 && tier.PricePer1MOutput >= 0
                && (tier.PricePer1MCacheRead ?? 0m) >= 0 && (tier.PricePer1MCacheWrite ?? 0m) >= 0 && (tier.PricePer1MCacheWrite1h ?? 0m) >= 0)
            && (item.ServiceTierPrices?.Values ?? []).All(HasNoNegativeRate);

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
    public async Task<IReadOnlyList<ModelPricing>?> GetProviderTableAsync(string provider, CancellationToken cancellationToken = default)
    {
        var pricingProvider = _providers.FirstOrDefault(p => p.ProviderName.Equals(provider, StringComparison.OrdinalIgnoreCase));
        if (pricingProvider == null) return null;

        if (TryReadFresh(provider, out var fresh))
        {
            return fresh;
        }

        // One fetch at a time per provider: concurrent callers wait for it and then read what it stored.
        var gate = _fetchGates.GetOrAdd(provider, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryReadFresh(provider, out fresh))
            {
                return fresh;
            }

            try
            {
                var allPricing = await pricingProvider.GetAllPricingAsync(cancellationToken).ConfigureAwait(false);
                var listed = allPricing.ToList();
                var pricingList = listed.Where(HasNoNegativeRate).ToList();
                var dropped = listed.Count - pricingList.Count;
                if (dropped > 0)
                {
                    // A negative rate would book a negative cost and lower a budget's spend: the row is treated as not listed.
                    _logger?.LogWarning(
                        "The price table of provider {Provider} has {Count} rows with a negative rate; they were ignored.", provider, dropped);
                }

                _cache[provider] = (_timeProvider.GetUtcNow().Add(_cacheDuration), pricingList);
                _failedUntil.TryRemove(provider, out _);

                return pricingList;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _failedUntil[provider] = _timeProvider.GetUtcNow().Add(_failureBackoff);
                TableFetchFailures.Add(1, new KeyValuePair<string, object?>("provider", provider));
                _logger?.LogWarning(
                    exception,
                    "Could not fetch the price table of provider {Provider}; using {Source} and not trying again for {Backoff}",
                    provider,
                    _cache.ContainsKey(provider) ? "the last table it returned" : "the bundled catalog",
                    _failureBackoff);
                return _cache.TryGetValue(provider, out var staleEntry) ? AsList(staleEntry.Pricing) : null;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private bool TryReadFresh(string provider, out IReadOnlyList<ModelPricing>? table)
    {
        var now = _timeProvider.GetUtcNow();
        if (_cache.TryGetValue(provider, out var entry) && entry.Expiration > now)
        {
            table = AsList(entry.Pricing);
            return true;
        }

        if (_failedUntil.TryGetValue(provider, out var until) && until > now)
        {
            table = _cache.TryGetValue(provider, out var stale) ? AsList(stale.Pricing) : null;
            return true;
        }

        table = null;
        return false;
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
