using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.OpenRouter.Configuration;
using Lari.AI.Providers.OpenRouter.Transport;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace Lari.AI.Providers.OpenRouter.Pricing;

/// <summary>
/// Reads live token rates from OpenRouter's public model catalog. The request
/// includes every output modality so token-priced embedding models are present
/// as well as chat models. Pricing fields arrive in USD per token; OpenRouter
/// cache rates and context-price overrides are mapped to the shared per-1M
/// contract. Missing or malformed prices are omitted, never interpreted as free.
/// </summary>
public sealed class OpenRouterPricingProvider : IPricingProvider
{
    private const string CatalogPath = "/models?output_modalities=all";
    private readonly HttpClient _httpClient;
    private readonly OpenRouterOptions _options;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    /// <summary>Creates the provider over the base URL of <paramref name="options"/>.</summary>
    /// <param name="options">The settings; only <see cref="OpenRouterOptions.BaseUrl"/> is used.</param>
    /// <param name="httpClient">The client that reads the catalog; a new plain <see cref="HttpClient"/> when <see langword="null"/>. No key is sent by this class, so a supplied client must carry any header it needs.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public OpenRouterPricingProvider(OpenRouterOptions options, HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _httpClient = httpClient ?? new HttpClient();
    }

    /// <summary>The provider name, <c>openrouter</c>.</summary>
    public string ProviderName => "openrouter";

    /// <summary>Finds the rate of one model in the live catalog, matching the model name case-insensitively.</summary>
    /// <param name="modelId">The OpenRouter model id.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The pricing, or <see langword="null"/> when the model is not listed or has no usable price.</returns>
    public async Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
    {
        var all = await GetAllPricingAsync(cancellationToken);
        return all.FirstOrDefault(model => model.ModelName.Equals(modelId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Reads <c>/models?output_modalities=all</c> and returns one entry per model that has valid prompt and completion prices
    /// (the first entry wins when an id repeats, case-insensitively). A failed or unreadable catalog request is swallowed, so the
    /// list may then hold only the <c>openrouter/free</c> alias, which is always added at a price of zero.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call; cancellation is not swallowed.</param>
    /// <returns>The pricing entries, with no particular order.</returns>
    public async Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
    {
        var url = $"{_options.BaseUrl.TrimEnd('/')}{CatalogPath}";
        var pricing = new Dictionary<string, ModelPricing>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var response = await _httpClient.GetFromJsonAsync<OpenRouterModelsResponse>(url, JsonOptions, cancellationToken);
            foreach (var item in response?.Data?.Select(Parse).OfType<ModelPricing>() ?? [])
            {
                pricing.TryAdd(item.ModelName, item);
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The free router is a documented zero-price alias even if the
            // public catalog is temporarily unavailable.
        }

        // OpenRouter's free router is an alias rather than a normal catalog row.
        // Its own documented model charge is $0; the alias always selects a free
        // model, though request and provider-side charges are still outside this estimate.
        pricing.TryAdd("openrouter/free", new ModelPricing("openrouter/free", 0m, 0m, 0m, 0m));

        return pricing.Values.ToArray();
    }

    private static ModelPricing? Parse(OpenRouterModelData model)
    {
        var source = model.Pricing;
        var input = ParsePrice(source?.Prompt);
        var output = ParsePrice(source?.Completion);
        if (input is null || output is null)
        {
            return null;
        }

        var tiers = source?.Overrides?
            .Where(item => item.MinimumPromptTokens is >= 0)
            .Select(item => new
            {
                item.MinimumPromptTokens,
                Input = ParsePrice(item.Prompt),
                Output = ParsePrice(item.Completion),
                CacheRead = ParsePrice(item.InputCacheRead),
                CacheWrite = ParsePrice(item.InputCacheWrite)
            })
            .Where(item => item.Input is not null && item.Output is not null)
            .Select(item => new ModelPricingTier(
                item.MinimumPromptTokens!.Value,
                item.Input!.Value * 1_000_000m,
                item.Output!.Value * 1_000_000m,
                item.CacheRead * 1_000_000m,
                item.CacheWrite * 1_000_000m))
            .OrderBy(item => item.MinimumPromptTokens)
            .ToArray();

        return new ModelPricing(
            model.Id,
            input.Value * 1_000_000m,
            output.Value * 1_000_000m,
            ParsePrice(source?.InputCacheRead) * 1_000_000m,
            ParsePrice(source?.InputCacheWrite) * 1_000_000m,
            Tiers: tiers is { Length: > 0 } ? tiers : null);
    }

    private static decimal? ParsePrice(string? price)
        => decimal.TryParse(price, NumberStyles.Any, CultureInfo.InvariantCulture, out var result)
            && result >= 0
                ? result
                : null;
}
