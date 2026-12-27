using System.Globalization;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Providers.Amazon.Pricing;

/// <summary>
/// Reads regional on-demand token prices from the official AWS Price List Bulk
/// API, joining AWS foundation model names to exact Bedrock model IDs. The
/// current LiteLLM catalog supplements official rows in us-east-1. Anthropic
/// inference-profile rates are maintained from Anthropic's Bedrock price sheet
/// because most Marketplace SKUs are absent from AWS's bulk catalog; region-
/// specific pricing is never inferred from a different AWS Region.
/// <c>PricingService</c> caches this catalog for an hour and retains stale rows
/// after a refresh failure.
/// </summary>
public sealed class BedrockPricingProvider : IPricingProvider, IPricingCatalogScope
{
    /// <summary>The bundled catalog lists the us-east-1 on-demand rates; no other region inherits them.</summary>
    public bool CatalogPricesApply => _region.Equals("us-east-1", StringComparison.OrdinalIgnoreCase);

    /// <summary>URL of the LiteLLM pricing catalog (a public JSON file on GitHub), used as a fallback in us-east-1.</summary>
    public const string CatalogUrl =
        "https://raw.githubusercontent.com/BerriAI/litellm/main/model_prices_and_context_window.json";

    /// <summary>URL template of the AWS Price List Bulk API file of Amazon Bedrock; the placeholder is the Region.</summary>
    public const string OfficialCatalogUrlFormat =
        "https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/AmazonBedrock/current/{0}/index.json";

    private readonly HttpClient _httpClient;
    private readonly string _region;
    private readonly Func<CancellationToken, Task<IReadOnlyList<BedrockPricingModelInfo>>>? _modelCatalog;

    /// <summary>Largest price list or catalog download that is parsed; AWS's regional list is a few megabytes.</summary>
    internal long MaxDownloadBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Creates the provider.</summary>
    /// <param name="httpClient">HTTP client used to fetch the catalogs; a new client is created when <see langword="null"/>.</param>
    /// <param name="region">AWS Region the prices are resolved for; <c>us-east-1</c> when blank.</param>
    /// <param name="modelCatalog">Source of the Bedrock model list used to join the AWS price list to model ids; without it only the built-in prices and the fallback are used.</param>
    public BedrockPricingProvider(
        HttpClient? httpClient = null,
        string? region = null,
        Func<CancellationToken, Task<IReadOnlyList<BedrockPricingModelInfo>>>? modelCatalog = null)
    {
        _httpClient = httpClient ?? new HttpClient();
        _region = string.IsNullOrWhiteSpace(region) ? "us-east-1" : region.Trim();
        _modelCatalog = modelCatalog;
    }

    /// <summary>Provider name: <c>amazon-bedrock</c>.</summary>
    public string ProviderName => "amazon-bedrock";

    /// <inheritdoc/>
    /// <remarks>Matches the model id case-insensitively in the combined price list.</remarks>
    public async Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
    {
        var all = await GetAllPricingAsync(cancellationToken).ConfigureAwait(false);
        return all.FirstOrDefault(m => m.ModelName.Equals(modelId, StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Starts from the built-in seed prices, overrides them with the official AWS regional price list when a model catalog is available, and, only for us-east-1, adds LiteLLM entries for ids not yet priced.
    /// A failed download is ignored and the remaining sources are returned. Prices are USD per million tokens.
    /// </remarks>
    public async Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
    {
        var pricing = BuildOfficialSeedPricing(_region)
            .ToDictionary(item => item.ModelName, StringComparer.OrdinalIgnoreCase);

        if (_modelCatalog is not null)
        {
            try
            {
                var models = await _modelCatalog(cancellationToken).ConfigureAwait(false);
                var url = string.Format(
                    CultureInfo.InvariantCulture,
                    OfficialCatalogUrlFormat,
                    Uri.EscapeDataString(_region));
                var priceList = Encoding.UTF8.GetString(await DownloadAsync(url, cancellationToken).ConfigureAwait(false));

                foreach (var item in ParseOfficialPriceList(priceList, models, _region))
                {
                    // AWS's regional list is the billing source of truth.
                    pricing[item.ModelName] = item;
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Keep seeds and, in us-east-1 only, the community fallback.
            }
        }

        // LiteLLM adds IDs the AWS foundation catalog does not expose (for
        // example some custom or embedding aliases). It is a fallback only for
        // the region its Bedrock rates represent; never apply those values to
        // another region where AWS publishes different prices.
        if (_region.Equals("us-east-1", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var body = new MemoryStream(await DownloadAsync(CatalogUrl, cancellationToken).ConfigureAwait(false));
                var catalog = await JsonSerializer.DeserializeAsync<Dictionary<string, LiteLlmModelEntry>>(
                    body,
                    JsonSerializerOptions.Web,
                    cancellationToken).ConfigureAwait(false);
                foreach (var item in ParseBedrockEntries(catalog ?? new Dictionary<string, LiteLlmModelEntry>()))
                {
                    pricing.TryAdd(item.ModelName, item);
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Keep the official regional list and checked-in seeds.
            }
        }

        return pricing.Values.ToArray();
    }

    // The body is read with a bound. HttpClient.Timeout stops at the response headers here, so it is applied to the body too.
    private async Task<byte[]> DownloadAsync(string url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_httpClient.Timeout != Timeout.InfiniteTimeSpan) timeout.CancelAfter(_httpClient.Timeout);
        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await BoundedBodyReader.TryReadAsync(response.Content, MaxDownloadBytes, timeout.Token).ConfigureAwait(false)
            ?? throw new InvalidDataException("The price list is larger than the download limit.");
    }

    /// <summary>
    /// Parses AWS's public regional price list and joins product display names
    /// to IDs returned by Bedrock <c>ListFoundationModels</c>.
    /// </summary>
    public static IEnumerable<ModelPricing> ParseOfficialPriceList(
        string json,
        IReadOnlyList<BedrockPricingModelInfo> models,
        string region)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!TryGet(root, "products", out var products)
            || products.ValueKind != JsonValueKind.Object
            || !TryGet(root, "terms", out var terms)
            || !TryGet(terms, "OnDemand", out var onDemand))
        {
            return [];
        }

        var modelsByName = models
            .Where(model => !string.IsNullOrWhiteSpace(model.ModelId)
                && !string.IsNullOrWhiteSpace(model.ModelName))
            .GroupBy(model => model.ModelName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var rates = new Dictionary<string, ModelRateComponents>(StringComparer.OrdinalIgnoreCase);

        foreach (var productProperty in products.EnumerateObject())
        {
            var product = productProperty.Value;
            if (!string.Equals(GetString(product, "productFamily"), "Amazon Bedrock", StringComparison.OrdinalIgnoreCase)
                || !TryGet(product, "attributes", out var attributes)
                || !string.Equals(GetString(attributes, "regionCode"), region, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var modelName = GetString(attributes, "model");
            if (modelName is null || !modelsByName.TryGetValue(modelName, out var modelMatches))
            {
                continue;
            }

            var usageType = GetString(attributes, "usagetype") ?? string.Empty;
            var inferenceType = GetString(attributes, "inferenceType") ?? string.Empty;
            var billingMode = $"{inferenceType} {usageType}";
            if (new[] { "batch", "flex", "priority", "custom-model", "provisioned", "training" }
                .Any(mode => billingMode.Contains(mode, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var category = ClassifyRate(inferenceType, usageType);
            if (category is null || !TryGet(onDemand, productProperty.Name, out var skuTerms))
            {
                continue;
            }

            foreach (var term in skuTerms.EnumerateObject())
            {
                if (!TryGet(term.Value, "priceDimensions", out var dimensions)
                    || dimensions.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var dimension in dimensions.EnumerateObject())
                {
                    var price = ReadPerMillionTokenPrice(dimension.Value);
                    if (price is null) continue;

                    foreach (var model in modelMatches)
                    {
                        if (!model.SupportsTextOutput
                            && !(model.SupportsEmbeddings && category == RateCategory.Input))
                        {
                            continue;
                        }

                        if (!rates.TryGetValue(model.ModelId, out var components))
                        {
                            components = new ModelRateComponents(model);
                            rates.Add(model.ModelId, components);
                        }

                        components.Set(category.Value, price.Value);
                    }
                }
            }
        }

        var result = new List<ModelPricing>();
        foreach (var components in rates.Values)
        {
            if (components.Input is null
                || (components.Model.SupportsTextOutput && components.Output is null))
            {
                continue;
            }

            var output = components.Output ?? 0m;
            var pricing = new ModelPricing(
                components.Model.ModelId,
                components.Input.Value,
                output,
                components.CacheRead,
                components.CacheWrite,
                Currency: "USD");

            result.Add(pricing);
        }

        return result;
    }

    private static RateCategory? ClassifyRate(string? inferenceType, string usageType)
    {
        if (inferenceType?.Contains("cache read", StringComparison.OrdinalIgnoreCase) == true
            || usageType.Contains("cache-read-input-token-count", StringComparison.OrdinalIgnoreCase))
        {
            return RateCategory.CacheRead;
        }

        if (inferenceType?.Contains("cache write", StringComparison.OrdinalIgnoreCase) == true
            || usageType.Contains("cache-write-input-token-count", StringComparison.OrdinalIgnoreCase))
        {
            return RateCategory.CacheWrite;
        }

        if (inferenceType?.Contains("input token", StringComparison.OrdinalIgnoreCase) == true
            || usageType.EndsWith("-input-tokens", StringComparison.OrdinalIgnoreCase))
        {
            return RateCategory.Input;
        }

        if (inferenceType?.Contains("output token", StringComparison.OrdinalIgnoreCase) == true
            || usageType.EndsWith("-output-tokens", StringComparison.OrdinalIgnoreCase))
        {
            return RateCategory.Output;
        }

        return null;
    }

    private static decimal? ReadPerMillionTokenPrice(JsonElement dimension)
    {
        var unit = GetString(dimension, "unit");
        if (unit is null || !unit.Contains("token", StringComparison.OrdinalIgnoreCase)
            || !TryGet(dimension, "pricePerUnit", out var pricePerUnit))
        {
            return null;
        }

        var usd = GetString(pricePerUnit, "USD");
        if (!decimal.TryParse(usd, NumberStyles.Number, CultureInfo.InvariantCulture, out var value)
            || value < 0)
        {
            return null;
        }

        if (unit.StartsWith("1K", StringComparison.OrdinalIgnoreCase)) return value * 1_000m;
        if (unit.StartsWith("1M", StringComparison.OrdinalIgnoreCase)) return value;
        if (unit.Equals("token", StringComparison.OrdinalIgnoreCase)) return value * 1_000_000m;
        return null;
    }

    private static bool TryGet(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(propertyName, out value))
        {
            return true;
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement element, string propertyName)
        => TryGet(element, propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Converts the Bedrock entries of the LiteLLM catalog (<c>chat</c> and <c>embedding</c> modes, provider starting with <c>bedrock</c>) into prices in USD per million tokens, keyed by the catalog's model key.</summary>
    /// <param name="catalog">The parsed catalog.</param>
    /// <returns>The prices; entries without an input price, or a chat entry without an output price, are skipped.</returns>
    public static IEnumerable<ModelPricing> ParseBedrockEntries(IReadOnlyDictionary<string, LiteLlmModelEntry> catalog)
        => catalog
            .Where(entry =>
                (string.Equals(entry.Value.Mode, "chat", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(entry.Value.Mode, "embedding", StringComparison.OrdinalIgnoreCase))
                && entry.Value.LitellmProvider is not null
                && entry.Value.LitellmProvider.StartsWith("bedrock", StringComparison.OrdinalIgnoreCase)
                && entry.Value.InputCostPerToken is not null
                && (string.Equals(entry.Value.Mode, "embedding", StringComparison.OrdinalIgnoreCase)
                    || entry.Value.OutputCostPerToken is not null))
            .Select(entry => new ModelPricing(
                entry.Key,
                entry.Value.InputCostPerToken!.Value * 1_000_000m,
                (entry.Value.OutputCostPerToken ?? 0m) * 1_000_000m,
                entry.Value.CacheReadInputTokenCost is { } cacheRead ? cacheRead * 1_000_000m : null,
                entry.Value.CacheCreationInputTokenCost is { } cacheWrite ? cacheWrite * 1_000_000m : null,
                Currency: "USD"))
            .ToList();

    /// <summary>
    /// Official Standard, on-demand seed rates (USD per million tokens).
    /// Anthropic Bedrock prices are maintained from Anthropic's provider-specific
    /// price sheet because AWS's bulk list omits those Marketplace SKUs. Profile
    /// prefixes retain their global versus geographic rate. Amazon Nova/Titan
    /// seeds are scoped to us-east-1; other AWS models come from the regional list.
    /// </summary>
    public static IEnumerable<ModelPricing> BuildOfficialSeedPricing(string? region = null)
    {
        var selectedRegion = string.IsNullOrWhiteSpace(region) ? "us-east-1" : region.Trim();
        var pricing = BuildAnthropicBedrockSeedPricing(selectedRegion)
            .ToDictionary(item => item.ModelName, StringComparer.OrdinalIgnoreCase);

        if (selectedRegion.Equals("us-east-1", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var item in new ModelPricing[]
            {
                new("amazon.nova-micro-v1:0", 0.035m, 0.14m),
                new("amazon.nova-lite-v1:0", 0.06m, 0.24m),
                new("amazon.nova-pro-v1:0", 0.80m, 3.20m),
                new("amazon.nova-2-lite-v1:0", 0.33m, 2.75m, 0.0825m),
                new("global.amazon.nova-2-lite-v1:0", 0.30m, 2.50m, 0.075m),
                new("amazon.titan-text-express-v1", 0.20m, 0.60m),
                new("amazon.titan-embed-text-v1", 0.10m, 0m),
                new("amazon.titan-embed-text-v2:0", 0.02m, 0m)
            })
            {
                pricing[item.ModelName] = item;
            }
        }

        return pricing.Values.ToArray();
    }

    private static IEnumerable<ModelPricing> BuildAnthropicBedrockSeedPricing(string region)
    {
        var isGovCloud = region.StartsWith("us-gov-", StringComparison.OrdinalIgnoreCase);
        foreach (var seed in AnthropicBedrockSeeds)
        {
            var regionalRate = isGovCloud ? seed.GovCloud : seed.Geographic;
            if (regionalRate is not null && seed.IncludeBareModelId)
            {
                yield return CreatePricing(seed.ModelId, regionalRate, isGovCloud
                    ? seed.GovCloudLongContext
                    : seed.GeographicLongContext);
            }

            if (regionalRate is not null)
            {
                foreach (var prefix in seed.ProfilePrefixes ?? DefaultGeographicProfilePrefixes)
                {
                    yield return CreatePricing($"{prefix}.{seed.ModelId}", regionalRate, isGovCloud
                        ? seed.GovCloudLongContext
                        : seed.GeographicLongContext);
                }
            }

            var globalRate = isGovCloud ? seed.GovCloud : seed.Global;
            if (globalRate is not null)
            {
                yield return CreatePricing($"global.{seed.ModelId}", globalRate, isGovCloud
                    ? seed.GovCloudLongContext
                    : seed.GlobalLongContext);
            }
        }
    }

    private static ModelPricing CreatePricing(string modelId, BedrockTokenRates rates, ModelPricingTier? tier)
        => new(
            modelId,
            rates.Input,
            rates.Output,
            rates.CacheRead,
            rates.CacheWrite5Minute,
            Currency: "USD",
            Tiers: tier is null ? null : [tier]);

    // All listed profiles use the published geographic/in-region price. The
    // model catalog and regional-availability docs define which prefixes exist.
    private static readonly string[] DefaultGeographicProfilePrefixes =
        ["us", "ca", "eu", "au", "jp", "apac"];

    /// <summary>
    /// Anthropic List Prices, AWS Bedrock table, checked 2026-11-23 (not re-verified against AWS's own pricing page: that page
    /// did not show the Claude table when fetched on 2026-11-25, so no rate was changed). Cache writes use the 5-minute
    /// price. Converse reports the TTL split (<c>usage.cacheDetails</c>) and the adapter passes the one-hour part as
    /// <c>cache_write_1h_input_tokens</c>, but no one-hour write rate is listed here until AWS publishes it in a source
    /// that can be checked, so one-hour writes are priced at the 5-minute rate (an underestimate).
    /// </summary>
    private static readonly AnthropicBedrockSeed[] AnthropicBedrockSeeds =
    [
        new("anthropic.claude-opus-5-6", new(4m, 20m, 0.20m, 5m), new(4.40m, 22m, 0.22m, 5.50m), null),
        new("anthropic.claude-sonnet-5-6", new(2m, 10m, 0.10m, 2.50m), new(2.20m, 11m, 0.11m, 2.75m), null),
        new("anthropic.claude-opus-5-5", new(4m, 20m, 0.20m, 5m), new(4.40m, 22m, 0.22m, 5.50m), new(4.80m, 24m, 0.24m, 6m)),
        new("anthropic.claude-sonnet-5-5", new(2m, 10m, 0.10m, 2.50m), new(2.20m, 11m, 0.11m, 2.75m), new(2.40m, 12m, 0.12m, 3m)),
        new(
            "anthropic.claude-haiku-5-5",
            new(0.10m, 0.50m, 0.01m, 0.125m),
            new(0.11m, 0.55m, 0.011m, 0.1375m),
            new(0.12m, 0.60m, 0.012m, 0.15m),
            GlobalLongContext: new ModelPricingTier(100_001, 0.50m, 2.50m, 0.05m, 0.625m),
            GeographicLongContext: new ModelPricingTier(100_001, 0.55m, 2.75m, 0.055m, 0.6875m),
            GovCloudLongContext: new ModelPricingTier(100_001, 0.60m, 3m, 0.06m, 0.75m)),
        new("anthropic.claude-fable-5-2", new(8m, 40m, 0.20m, 10m), new(8.80m, 44m, 0.22m, 11m), new(9.60m, 48m, 0.24m, 12m)),
        // AWS documents Mythos 5.2 as the same underlying model as Fable 5.2;
        // its different safety profile uses the same published token rates.
        new("anthropic.claude-mythos-5-2", new(8m, 40m, 0.20m, 10m), new(8.80m, 44m, 0.22m, 11m), new(9.60m, 48m, 0.24m, 12m)),
        new("anthropic.claude-mythos-5-1", new(10m, 50m, 0.25m, 12.50m), new(11m, 55m, 0.275m, 13.75m), null),
        new("anthropic.claude-fable-5-1", new(10m, 50m, 0.25m, 12.50m), new(11m, 55m, 0.275m, 13.75m), new(12m, 60m, 0.30m, 15m)),
        new("anthropic.claude-opus-5", new(5m, 25m, 0.50m, 6.25m), new(5.50m, 27.50m, 0.55m, 6.875m), new(6m, 30m, 0.60m, 7.50m)),
        new("anthropic.claude-sonnet-5", new(2m, 10m, 0.20m, 2.50m), new(2.20m, 11m, 0.22m, 2.75m), new(2.40m, 12m, 0.24m, 3m)),
        new("anthropic.claude-mythos-5", null, new(11m, 55m, 1.10m, 13.75m), null),
        new("anthropic.claude-fable-5", new(10m, 50m, 1m, 12.50m), new(11m, 55m, 1.10m, 13.75m), null),
        new("anthropic.claude-opus-4-8", new(5m, 25m, 0.50m, 6.25m), new(5.50m, 27.50m, 0.55m, 6.875m), new(6m, 30m, 0.60m, 7.50m)),
        new("anthropic.claude-opus-4-7", new(5m, 25m, 0.50m, 6.25m), new(5.50m, 27.50m, 0.55m, 6.875m), null),
        new("anthropic.claude-opus-4-6-v1", new(5m, 25m, 0.50m, 6.25m), new(5.50m, 27.50m, 0.55m, 6.875m), new(6m, 30m, 0.60m, 7.50m)),
        new("anthropic.claude-sonnet-4-6", new(3m, 15m, 0.30m, 3.75m), new(3.30m, 16.50m, 0.33m, 4.125m), new(3.60m, 18m, 0.36m, 4.50m)),
        new("anthropic.claude-opus-4-5-20251101-v1:0", new(5m, 25m, 0.50m, 6.25m), new(5.50m, 27.50m, 0.55m, 6.875m), null),
        new("anthropic.claude-sonnet-4-5-20250929-v1:0", new(3m, 15m, 0.30m, 3.75m), new(3.30m, 16.50m, 0.33m, 4.125m), new(3.60m, 18m, 0.36m, 4.50m)),
        new("anthropic.claude-haiku-4-5-20251001-v1:0", new(1m, 5m, 0.10m, 1.25m), new(1.10m, 5.50m, 0.11m, 1.375m), null),
        new(
            "anthropic.claude-opus-4-1-20250805-v1:0",
            null,
            new(15m, 75m, 1.50m, 18.75m),
            null,
            IncludeBareModelId: false,
            ProfilePrefixes: ["us"])
    ];

    private sealed record AnthropicBedrockSeed(
        string ModelId,
        BedrockTokenRates? Global,
        BedrockTokenRates? Geographic,
        BedrockTokenRates? GovCloud,
        bool IncludeBareModelId = true,
        string[]? ProfilePrefixes = null,
        ModelPricingTier? GlobalLongContext = null,
        ModelPricingTier? GeographicLongContext = null,
        ModelPricingTier? GovCloudLongContext = null);

    private sealed record BedrockTokenRates(
        decimal Input,
        decimal Output,
        decimal CacheRead,
        decimal CacheWrite5Minute);

    private enum RateCategory
    {
        Input,
        Output,
        CacheRead,
        CacheWrite
    }

    private sealed class ModelRateComponents(BedrockPricingModelInfo model)
    {
        public BedrockPricingModelInfo Model { get; } = model;
        public decimal? Input { get; private set; }
        public decimal? Output { get; private set; }
        public decimal? CacheRead { get; private set; }
        public decimal? CacheWrite { get; private set; }

        public void Set(RateCategory category, decimal value)
        {
            switch (category)
            {
                case RateCategory.Input: Input = value; break;
                case RateCategory.Output: Output = value; break;
                case RateCategory.CacheRead: CacheRead = value; break;
                case RateCategory.CacheWrite: CacheWrite = value; break;
                default: throw new ArgumentOutOfRangeException(nameof(category), category, null);
            }
        }
    }
}
