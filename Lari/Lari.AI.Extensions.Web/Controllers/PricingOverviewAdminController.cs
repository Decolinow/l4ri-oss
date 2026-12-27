using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Catalog;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The single answer to "what price is in force?": one row per model that has a price anywhere (administrator override,
/// the provider's table including <c>Modules:&lt;module&gt;:Pricing</c> rows, the bundled catalog) or that an agent of the
/// caller's tenant uses. Each row carries the effective price and its source, the table price it overrides, the override
/// metadata (who, when, why) and the agents that use the model. Overrides are host-wide.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.BillingManage)]
[Route("api/admin/pricing/overview")]
public sealed class PricingOverviewAdminController : ControllerBase
{
    /// <summary>Source label of a price that comes from the host configuration.</summary>
    public const string HostConfigSource = "host-config";
    /// <summary>Source label of a model with no known price.</summary>
    public const string UnknownSource = "unknown";

    private readonly IPricingCatalog _catalog;
    private readonly IPricingService? _pricing;
    private readonly IEmbeddingPricingOverrideStore? _overrides;
    private readonly IEnumerable<IPricingProvider> _providers;
    private readonly IAgentRegistry? _agents;
    private readonly IConfiguration? _configuration;
    private readonly BillingOptions _options;
    private readonly TimeProvider _time;
    private readonly IUserAccessStore? _users;
    private readonly IGenerationUsageStore? _generationUsage;

    /// <summary>How far back the generation calls without a price are read to list their models.</summary>
    public const int UnpricedGenerationWindowDays = 90;

    /// <summary>Builds the controller; every collaborator is optional and the answer degrades to what is registered.</summary>
    /// <param name="catalog">Bundled catalog; defaults to <c>PricingCatalog.Embedded</c>.</param>
    /// <param name="pricing">Pricing service; it must implement <c>IPricingSourceService</c> or the action answers 503.</param>
    /// <param name="overrides">Host-wide price override store.</param>
    /// <param name="providers">Provider price tables (live or seeded data, module pricing rows); a table that throws is skipped.</param>
    /// <param name="agents">Agent registry, used to list the agents of the caller's tenant that use each model.</param>
    /// <param name="configuration">Host configuration, read to tell whether a provider price comes from a <c>Modules:&lt;module&gt;:Pricing</c> section (labelled <see cref="HostConfigSource"/>).</param>
    /// <param name="options">Billing options; <c>CatalogStaleAfterDays</c> sets the staleness threshold.</param>
    /// <param name="time">Clock; defaults to <see cref="TimeProvider.System"/>.</param>
    /// <param name="users">Store used to show the display name of whoever last changed an override.</param>
    /// <param name="generationUsage">Generation usage store, used to count recent calls recorded without a price.</param>
    public PricingOverviewAdminController(
        IPricingCatalog? catalog = null,
        IPricingService? pricing = null,
        IEmbeddingPricingOverrideStore? overrides = null,
        IEnumerable<IPricingProvider>? providers = null,
        IAgentRegistry? agents = null,
        IConfiguration? configuration = null,
        BillingOptions? options = null,
        TimeProvider? time = null,
        IUserAccessStore? users = null,
        IGenerationUsageStore? generationUsage = null)
    {
        _generationUsage = generationUsage;
        _catalog = catalog ?? PricingCatalog.Embedded;
        _pricing = pricing;
        _overrides = overrides;
        _providers = providers ?? [];
        _agents = agents;
        _configuration = configuration;
        _options = options ?? new BillingOptions();
        _time = time ?? TimeProvider.System;
        _users = users;
    }

    private sealed class Row
    {
        public required string Provider { get; init; }
        public required string ModelId { get; set; }
        public string LookupProvider { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string Kind { get; set; } = PricingKinds.Chat;
        public string Currency { get; set; } = "USD";
        public PricingCatalogEntry? Entry { get; set; }
        public string? CatalogAsOf { get; set; }
        public EmbeddingPricingOverride? Override { get; set; }
        public SortedSet<string> Agents { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Generation calls of the caller's tenant (last <see cref="UnpricedGenerationWindowDays"/> days) recorded with no price for this model.</summary>
        public long UnpricedGenerationCalls { get; set; }
    }

    /// <summary>
    /// <c>GET api/admin/pricing/overview</c>: one row per model with a price in force (override, provider table, bundled catalog) or used by an agent of
    /// the caller's tenant. Requires <c>lari.billing.manage</c>.
    /// </summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>
    /// 200 <c>{ overridesScope: "host", catalog (freshness), units, kinds, unitsByKind, items }</c>, each item with the effective price and its source,
    /// the table price it overrides, the override metadata and the agents using the model. 503 when the registered pricing service cannot report where a price comes from.
    /// </returns>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken cancellationToken)
    {
        if (_pricing is not IPricingSourceService sources)
        {
            return Problem(
                title: "Effective prices are unavailable",
                detail: "The registered pricing service does not report where a price comes from.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        var status = _catalog.GetStatus(today, _options.CatalogStaleAfterDays);
        var rows = new List<Row>();

        // Rows are merged on the exact provider and model id only; sibling ids (a regional variant) stay separate rows.
        Row? Find(string provider, string modelId)
            => rows.FirstOrDefault(row => row.Provider.Equals(provider, StringComparison.OrdinalIgnoreCase)
                && row.ModelId.Equals(modelId, StringComparison.OrdinalIgnoreCase));

        foreach (var info in _catalog.Providers)
        {
            foreach (var entry in _catalog.GetEntries(info.Provider))
            {
                rows.Add(new Row
                {
                    Provider = info.Provider,
                    ModelId = entry.Id,
                    LookupProvider = info.Provider,
                    DisplayName = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.Id : entry.DisplayName,
                    Kind = entry.Kind,
                    Currency = info.Currency,
                    Entry = entry,
                    CatalogAsOf = entry.AsOf ?? info.AsOf.ToString("yyyy-MM-dd")
                });
            }
        }

        // Provider tables (live or seeded data and Modules:<module>:Pricing rows): models the catalog does not list.
        foreach (var provider in _providers)
        {
            IEnumerable<ModelPricing> table;
            // The pricing service holds each table for its cache window; a provider whose table is a live download is not fetched again per request.
            try { table = (_pricing as IPricingTableSource) is { } cached ? await cached.GetProviderTableAsync(provider.ProviderName, cancellationToken) ?? [] : await provider.GetAllPricingAsync(cancellationToken); }
            catch (Exception exception) when (exception is not OperationCanceledException) { continue; }

            var canonical = CanonicalProvider(provider.ProviderName);
            foreach (var price in table)
            {
                if (Find(canonical, price.ModelName) is { } existing)
                {
                    existing.LookupProvider = provider.ProviderName;
                    continue;
                }

                rows.Add(new Row
                {
                    Provider = canonical,
                    ModelId = price.ModelName,
                    LookupProvider = provider.ProviderName,
                    DisplayName = price.ModelName,
                    Kind = price.PricePer1MOutput > 0 ? PricingKinds.Chat : PricingKinds.Embedding,
                    Currency = price.Currency
                });
            }
        }

        var overrides = _overrides is null ? [] : await _overrides.ListAsync(cancellationToken);
        // An override with no row of its own (a model no table lists) gets one.
        foreach (var pricingOverride in overrides)
        {
            var canonical = CanonicalProvider(pricingOverride.Provider);
            if (rows.Any(row => row.Provider.Equals(canonical, StringComparison.OrdinalIgnoreCase)
                && PricingModelKeys.Matches(pricingOverride.ModelName, row.ModelId))) continue;
            rows.Add(new Row
            {
                Provider = canonical,
                ModelId = pricingOverride.ModelName,
                LookupProvider = canonical,
                DisplayName = pricingOverride.ModelName,
                Kind = PricingOverrideMapping.KindOf(pricingOverride),
                Currency = pricingOverride.Currency
            });
        }

        await AddAgentModelsAsync(rows, Find, cancellationToken);
        await AddUnpricedGenerationModelsAsync(rows, Find, cancellationToken);

        // Every row gets the override that prices it, chosen like the pricing service chooses (best rank wins), so
        // the rows an override covers all show it and can edit or revert it.
        foreach (var row in rows)
        {
            row.Override = overrides
                .Where(candidate => CanonicalProvider(candidate.Provider).Equals(row.Provider, StringComparison.OrdinalIgnoreCase))
                .Select(candidate => (Override: candidate, Rank: PricingModelKeys.Rank(candidate.ModelName, row.ModelId)))
                .Where(pair => pair.Rank > 0)
                .OrderByDescending(pair => pair.Rank)
                .Select(pair => pair.Override)
                .FirstOrDefault();
            if (row.Override is { } covering && row.Entry is null) row.Kind = PricingOverrideMapping.KindOf(covering);
        }

        var effective = new Dictionary<Row, PricingResolution?>();
        var tables = new Dictionary<Row, PricingResolution?>();
        foreach (var group in rows.Where(row => row.Kind is PricingKinds.Chat or PricingKinds.Embedding).GroupBy(row => row.LookupProvider, StringComparer.OrdinalIgnoreCase))
        {
            var ids = group.Select(row => row.ModelId).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var resolved = await sources.ResolveManyAsync(group.Key, ids, cancellationToken);
            var tabled = await sources.ResolveTablesAsync(group.Key, ids, cancellationToken);
            foreach (var row in group)
            {
                effective[row] = resolved.GetValueOrDefault(row.ModelId);
                tables[row] = tabled.GetValueOrDefault(row.ModelId);
            }
        }

        var names = await ResolveUserNamesAsync(overrides, cancellationToken);
        var items = rows
            .OrderBy(row => row.Provider, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.ModelId, StringComparer.OrdinalIgnoreCase)
            .Select(row => Describe(row, effective.GetValueOrDefault(row), tables.GetValueOrDefault(row), today, names))
            .ToList();

        return Ok(new
        {
            overridesScope = "host",
            catalog = new
            {
                asOf = status.NewestAsOf.ToString("yyyy-MM-dd"),
                oldestAsOf = status.OldestAsOf.ToString("yyyy-MM-dd"),
                oldestAgeDays = status.OldestAgeDays,
                staleAfterDays = status.StaleAfterDays,
                isStale = status.IsStale,
                disclaimer = "Public list prices as of the stated dates. They may be outdated or differ from an invoice."
            },
            units = PricingUnits.All.Order(StringComparer.Ordinal),
            kinds = PricingKinds.All.Order(StringComparer.Ordinal),
            // The units each kind can be priced by: what its cost formula reads (the screen offers only these).
            unitsByKind = PricingKinds.All.ToDictionary(kind => kind, kind => PricingKindUnits.For(kind).Order(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal),
            items
        });
    }

    /// <summary>Maps the ids stored in <c>UpdatedBy</c> to display names of the caller's tenant, so the screen never has to show a raw user id.</summary>
    private async Task<IReadOnlyDictionary<string, string>> ResolveUserNamesAsync(IReadOnlyList<EmbeddingPricingOverride> overrides, CancellationToken cancellationToken)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        if (_users is null || string.IsNullOrWhiteSpace(tenantId) || overrides.Count == 0) return new Dictionary<string, string>();
        var wanted = overrides.Select(item => item.UpdatedBy).Where(id => !string.IsNullOrWhiteSpace(id)).ToHashSet(StringComparer.Ordinal);
        var profiles = await _users.ListProfilesAsync(tenantId, cancellationToken);
        return profiles
            .Where(profile => wanted.Contains(profile.UserId) && !string.IsNullOrWhiteSpace(profile.DisplayName))
            .GroupBy(profile => profile.UserId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().DisplayName, StringComparer.Ordinal);
    }

    /// <summary>
    /// A model seen only in generation calls that could not be priced (no agent uses it, no table lists it) gets a row of its own, so the No price
    /// filter lists it and an administrator can set its price. A model that already has a row keeps it and gets the call count.
    /// </summary>
    private async Task AddUnpricedGenerationModelsAsync(List<Row> rows, Func<string, string, Row?> find, CancellationToken cancellationToken)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        if (_generationUsage is null || string.IsNullOrWhiteSpace(tenantId)) return;

        var until = _time.GetUtcNow();
        UsageAggregateResult aggregate;
        try
        {
            aggregate = await _generationUsage.AggregateAsync(tenantId, until.AddDays(-UnpricedGenerationWindowDays), until.AddTicks(1), cancellationToken: cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A store that cannot aggregate leaves the screen without this list; the prices themselves are unaffected.
            return;
        }

        foreach (var group in aggregate.Rows
                     .Where(item => item.Kind == UsageRollupKind.Generation && item.Measures.UnpricedCalls > 0
                         && !string.IsNullOrWhiteSpace(item.Provider) && !string.IsNullOrWhiteSpace(item.Model))
                     .GroupBy(item => (Provider: CanonicalProvider(item.Provider), Model: item.Model.Trim(), Kind: KindOfOperation(item.Operation))))
        {
            var row = find(group.Key.Provider, group.Key.Model);
            if (row is null)
            {
                row = new Row
                {
                    Provider = group.Key.Provider,
                    ModelId = group.Key.Model,
                    LookupProvider = group.Key.Provider,
                    DisplayName = group.Key.Model,
                    Kind = group.Key.Kind
                };
                rows.Add(row);
            }

            row.UnpricedGenerationCalls += group.Sum(item => item.Measures.UnpricedCalls);
        }
    }

    /// <summary>The kind of an unpriced generation row: its operation is the kind (<c>image</c>); anything unknown is <c>other</c>.</summary>
    private static string KindOfOperation(string operation)
    {
        var colon = operation.IndexOf(':', StringComparison.Ordinal);
        var kind = (colon < 0 ? operation : operation[..colon]).Trim().ToLowerInvariant();
        return PricingKinds.All.Contains(kind) && kind is not (PricingKinds.Chat or PricingKinds.Embedding) ? kind : "other";
    }

    private async Task AddAgentModelsAsync(List<Row> rows, Func<string, string, Row?> find, CancellationToken cancellationToken)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        if (_agents is null || string.IsNullOrWhiteSpace(tenantId)) return;

        foreach (var agent in await _agents.ListAsync(tenantId, cancellationToken))
        {
            if (string.IsNullOrWhiteSpace(agent.ModelId) || string.IsNullOrWhiteSpace(agent.ChatClientName)) continue;
            var provider = CanonicalProvider(agent.ChatClientName);
            var row = find(provider, agent.ModelId);
            if (row is null)
            {
                row = new Row { Provider = provider, ModelId = agent.ModelId.Trim(), LookupProvider = provider, DisplayName = agent.ModelId.Trim() };
                rows.Add(row);
            }

            row.Agents.Add(agent.Name);
        }
    }

    private object Describe(Row row, PricingResolution? effective, PricingResolution? table, DateOnly today, IReadOnlyDictionary<string, string> names)
    {
        var isToken = row.Kind is PricingKinds.Chat or PricingKinds.Embedding;
        var entryPrices = row.Entry is { IsVerified: true } verified ? verified.Prices : null;

        PriceView? tableView = null;
        if (isToken && table is not null)
        {
            tableView = FromModelPricing(table.Pricing, TableSource(row, table.Source));
        }
        else if (!isToken && entryPrices is not null)
        {
            tableView = new PriceView(PricingSources.Catalog, row.Currency, entryPrices, TiersOf(row.Entry));
        }

        PriceView? effectiveView;
        if (row.Override is { } pricingOverride && (!isToken || effective?.Source == PricingSources.Override))
        {
            effectiveView = new PriceView(
                PricingSources.Override,
                pricingOverride.Currency,
                PricingOverrideMapping.Prices(pricingOverride),
                pricingOverride.Tiers?.Select(tier => new TierView(tier.MinimumPromptTokens, tier.Prices)).ToList());
        }
        else if (isToken && effective is not null)
        {
            effectiveView = FromModelPricing(effective.Pricing, TableSource(row, effective.Source));
        }
        else
        {
            effectiveView = tableView;
        }

        var asOf = row.CatalogAsOf;
        int? ageDays = asOf is not null && DateOnly.TryParse(asOf, out var parsed) ? today.DayNumber - parsed.DayNumber : null;
        var knownElsewhere = effectiveView is not null;
        return new
        {
            key = $"{row.Provider}/{row.ModelId}",
            provider = row.Provider,
            modelId = row.ModelId,
            displayName = row.DisplayName,
            kind = row.Kind,
            currency = effectiveView?.Currency ?? row.Currency,
            effective = effectiveView is null ? new PriceView(UnknownSource, row.Currency, new Dictionary<string, decimal>(), null) : effectiveView,
            table = tableView,
            @override = row.Override is { } value
                ? new
                {
                    id = value.Id,
                    // The identity the override is stored under: it also prices every alias or vendor-prefixed sibling row it covers.
                    provider = value.Provider,
                    modelName = value.ModelName,
                    kind = PricingOverrideMapping.KindOf(value),
                    note = value.Note,
                    updatedAt = value.UpdatedAt,
                    updatedBy = value.UpdatedBy,
                    // The display name of the person, when that user belongs to the caller's tenant; null otherwise (overrides are host-wide).
                    updatedByName = names.GetValueOrDefault(value.UpdatedBy),
                    currency = value.Currency
                }
                : null,
            isVerified = row.Entry is null || row.Entry.IsVerified || knownElsewhere,
            unverifiedReason = row.Entry is { IsVerified: false } && !knownElsewhere ? row.Entry.UnverifiedReason : null,
            catalogEntry = row.Entry is not null,
            asOf,
            ageDays,
            isStale = ageDays is { } age && age > _options.CatalogStaleAfterDays,
            sourceUrl = row.Entry?.SourceUrl,
            usedByAgents = row.Agents.ToArray(),
            unpricedGenerationCalls = row.UnpricedGenerationCalls,
            configKey = effectiveView?.Source == HostConfigSource || tableView?.Source == HostConfigSource
                ? $"Modules:{row.LookupProvider}:Pricing:{row.ModelId}"
                : null
        };
    }

    /// <summary>A provider-table price is "Host config" when a <c>Modules:&lt;module&gt;:Pricing:&lt;model&gt;</c> row exists for the model.</summary>
    private string TableSource(Row row, string source)
    {
        if (source != PricingSources.Provider || _configuration is null) return source;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { row.Provider, row.LookupProvider };
        if (_catalog.Providers.FirstOrDefault(info => info.Provider.Equals(row.Provider, StringComparison.OrdinalIgnoreCase)) is { } info)
        {
            foreach (var alias in info.Aliases) names.Add(alias);
        }

        return names.Any(name => ConfiguredPricingKeys(name).Any(key => PricingModelKeys.Matches(key, row.ModelId)))
            ? HostConfigSource
            : source;
    }

    private readonly Dictionary<string, string[]> _configuredPricingKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The model keys of <c>Modules:&lt;name&gt;:Pricing</c>, read once per request: the rows of a provider share them, and enumerating the configuration per row is slow.</summary>
    private string[] ConfiguredPricingKeys(string name)
    {
        if (!_configuredPricingKeys.TryGetValue(name, out var keys))
        {
            keys = _configuration!.GetSection($"Modules:{name}:Pricing").GetChildren().Select(child => child.Key).ToArray();
            _configuredPricingKeys[name] = keys;
        }

        return keys;
    }

    private string CanonicalProvider(string provider)
    {
        var trimmed = provider.Trim();
        return _catalog.Providers.FirstOrDefault(info => info.Provider.Equals(trimmed, StringComparison.OrdinalIgnoreCase)
            || info.Aliases.Contains(trimmed, StringComparer.OrdinalIgnoreCase))?.Provider ?? trimmed.ToLowerInvariant();
    }

    private static PriceView FromModelPricing(ModelPricing pricing, string source)
    {
        var prices = new Dictionary<string, decimal>
        {
            [PricingUnits.Per1MInputTokens] = pricing.PricePer1MInput
        };
        if (pricing.PricePer1MOutput > 0 || pricing.PricePer1MCacheRead is not null) prices[PricingUnits.Per1MOutputTokens] = pricing.PricePer1MOutput;
        if (pricing.PricePer1MCacheRead is { } cacheRead) prices[PricingUnits.Per1MCacheReadTokens] = cacheRead;
        if (pricing.PricePer1MCacheWrite is { } cacheWrite) prices[PricingUnits.Per1MCacheWriteTokens] = cacheWrite;
        if (pricing.PricePer1MCacheWrite1h is { } cacheWrite1h) prices[PricingUnits.Per1MCacheWrite1hTokens] = cacheWrite1h;
        var tiers = pricing.Tiers?.Select(tier =>
        {
            var tierPrices = new Dictionary<string, decimal>
            {
                [PricingUnits.Per1MInputTokens] = tier.PricePer1MInput,
                [PricingUnits.Per1MOutputTokens] = tier.PricePer1MOutput
            };
            if (tier.PricePer1MCacheRead is { } read) tierPrices[PricingUnits.Per1MCacheReadTokens] = read;
            if (tier.PricePer1MCacheWrite is { } write) tierPrices[PricingUnits.Per1MCacheWriteTokens] = write;
            if (tier.PricePer1MCacheWrite1h is { } write1h) tierPrices[PricingUnits.Per1MCacheWrite1hTokens] = write1h;
            return new TierView(tier.MinimumPromptTokens, tierPrices);
        }).ToList();
        return new PriceView(source, pricing.Currency, prices, tiers);
    }

    private static List<TierView>? TiersOf(PricingCatalogEntry? entry)
        => entry?.Tiers?.Select(tier => new TierView(tier.MinimumPromptTokens, tier.Prices)).ToList();

    private sealed record PriceView(string Source, string Currency, IReadOnlyDictionary<string, decimal> Prices, List<TierView>? Tiers);

    private sealed record TierView(long MinimumPromptTokens, IReadOnlyDictionary<string, decimal> Prices);
}
