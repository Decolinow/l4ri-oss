using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Ports;
using System.Net.Http.Json;

namespace Lari.AI.Providers.Google.Pricing;

/// <summary>
/// Live pricing for Vertex AI chat models (Gemini, and Claude/Mistral/Llama
/// as hosted on Vertex). Vertex AI has no pricing-lookup API, so this
/// sources from LiteLLM's community-maintained pricing catalog
/// (<see cref="CatalogUrl"/>). LiteLLM splits Vertex models across several
/// <c>litellm_provider</c> values (<c>vertex_ai-language-models</c> for
/// Gemini, <c>vertex_ai-anthropic_models</c>, <c>vertex_ai-mistral_models</c>,
/// <c>vertex_ai-llama_models</c>, plus a catch-all <c>vertex_ai</c>) — all
/// are included. Only the non-Gemini groups prefix their key with
/// <c>vertex_ai/</c>; that prefix is stripped so every entry's
/// <see cref="ModelPricing.ModelName"/> matches the bare model id
/// <c>VertexAIChatClient.Metadata.DefaultModelId</c> reports (e.g.
/// <c>gemini-2.0-flash</c>), not <c>gemini/...</c> (Google AI Studio's
/// direct Gemini API — a different product/pricing, intentionally excluded).
/// <c>PricingService</c> (the caller) already caches this for an hour and
/// falls back to stale data on fetch failure, so no caching is duplicated
/// here.
/// </summary>
public sealed class VertexAIPricingProvider : IPricingProvider, IPricingCatalogScope
{
    /// <summary>The bundled catalog lists global-endpoint rates; regional locations carry a premium and stay unpriced.</summary>
    public bool CatalogPricesApply => string.Equals(_location, "global", StringComparison.OrdinalIgnoreCase);

    /// <summary>URL of the LiteLLM pricing catalog (a public JSON file on GitHub) that supplements the built-in official prices.</summary>
    public const string CatalogUrl =
        "https://raw.githubusercontent.com/BerriAI/litellm/main/model_prices_and_context_window.json";

    private const string VertexKeyPrefix = "vertex_ai/";

    private readonly HttpClient _httpClient;
    private readonly string _location;

    /// <summary>Creates the provider.</summary>
    /// <param name="httpClient">HTTP client used to fetch the catalog; a new client is created when <see langword="null"/> (it is never disposed by this class).</param>
    /// <param name="location">Vertex location the prices are resolved for; <c>us-central1</c> when blank. Regional locations carry a surcharge in the built-in prices, <c>global</c> does not.</param>
    public VertexAIPricingProvider(HttpClient? httpClient = null, string? location = null)
    {
        _httpClient = httpClient ?? new HttpClient();
        _location = string.IsNullOrWhiteSpace(location) ? "us-central1" : location.Trim();
    }

    /// <summary>Provider name: <c>vertex-ai</c>.</summary>
    public string ProviderName => "vertex-ai";

    /// <inheritdoc/>
    /// <remarks>Matches the model id case-insensitively in the combined price list.</remarks>
    public async Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
    {
        var all = await GetAllPricingAsync(cancellationToken);
        return all.FirstOrDefault(m => m.ModelName.Equals(modelId, StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc/>
    /// <remarks>Starts from the built-in official prices (<see cref="BuildOfficialSeedPricing"/>) and adds, for model ids not already priced, the Vertex entries of the LiteLLM catalog. A failed or unreachable catalog is ignored and the built-in prices are returned; prices are USD per million tokens.</remarks>
    public async Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
    {
        var pricing = BuildOfficialSeedPricing(DateTimeOffset.UtcNow, _location)
            .ToDictionary(item => item.ModelName, StringComparer.OrdinalIgnoreCase);
        try
        {
            var catalog = await _httpClient.GetFromJsonAsync<Dictionary<string, LiteLlmModelEntry>>(CatalogUrl, cancellationToken);
            if (catalog is not null)
            {
                foreach (var item in ParseVertexAIEntries(catalog))
                {
                    // First-party Google rates are authoritative for Google model IDs.
                    // LiteLLM fills the broad partner-model catalog and offline gaps.
                    pricing.TryAdd(item.ModelName, item);
                }
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A checked-in official seed keeps common Google model costs available
            // on first boot and when the public community catalog is unreachable.
        }

        return pricing.Values.ToArray();
    }

    /// <summary>Extracted for direct unit testing against a fixed catalog fixture.</summary>
    public static IEnumerable<ModelPricing> ParseVertexAIEntries(IReadOnlyDictionary<string, LiteLlmModelEntry> catalog)
        => catalog
            .Where(entry =>
                (string.Equals(entry.Value.Mode, "chat", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(entry.Value.Mode, "embedding", StringComparison.OrdinalIgnoreCase))
                && entry.Value.LitellmProvider is not null
                && entry.Value.LitellmProvider.StartsWith("vertex_ai", StringComparison.OrdinalIgnoreCase)
                && entry.Value.InputCostPerToken is not null
                && (string.Equals(entry.Value.Mode, "embedding", StringComparison.OrdinalIgnoreCase)
                    || entry.Value.OutputCostPerToken is not null))
            .Select(entry => new ModelPricing(
                entry.Key.StartsWith(VertexKeyPrefix, StringComparison.OrdinalIgnoreCase)
                    ? entry.Key[VertexKeyPrefix.Length..]
                    : entry.Key,
                entry.Value.InputCostPerToken!.Value * 1_000_000m,
                (entry.Value.OutputCostPerToken ?? 0m) * 1_000_000m,
                entry.Value.CacheReadInputTokenCost is { } cacheRead ? cacheRead * 1_000_000m : null,
                entry.Value.CacheCreationInputTokenCost is { } cacheWrite ? cacheWrite * 1_000_000m : null,
                Currency: "USD"))
            .ToList();

    /// <summary>
    /// Official Google model prices for the default Standard, online inference
    /// tier. Flex, Batch, Priority, and billing credits are excluded because
    /// this chat client does not select or report those billing modes. Prices
    /// are USD per million tokens. Region and dated prices are resolved from
    /// the configured Vertex location and current UTC date.
    /// </summary>
    public static IEnumerable<ModelPricing> BuildOfficialSeedPricing(DateTimeOffset now, string? location = null)
    {
        var global = string.Equals(location, "global", StringComparison.OrdinalIgnoreCase);
        var regionMultiplier = global ? 1m : 1.1m;
        var date = DateOnly.FromDateTime(now.UtcDateTime);

        decimal Regional(decimal value) => value * regionMultiplier;
        ModelPricing Tiered(string id, decimal input, decimal output, decimal cacheRead,
            decimal longInput, decimal longOutput, decimal longCacheRead)
            => new(id, input, output, cacheRead,
                Tiers: [new ModelPricingTier(200_001, longInput, longOutput, longCacheRead)]);
        ModelPricing GlobalTiered(string id, decimal input, decimal output, decimal cacheRead,
            decimal longInput, decimal longOutput, decimal longCacheRead)
            => new(id, input, output, cacheRead,
                Tiers: [new ModelPricingTier(200_001, longInput, longOutput, longCacheRead)]);

        var newYearRateApplies = date >= new DateOnly(2027, 1, 1);
        var decemberRateApplies = date >= new DateOnly(2026, 12, 1);

        var gemini4CacheWriteApplies = date >= new DateOnly(2027, 1, 12);
        decimal? CacheWrite(decimal value) => gemini4CacheWriteApplies ? Regional(value) : null;

        var pricing = new List<ModelPricing>
        {
            new("gemini-4-neon", Regional(3m), Regional(15m), Regional(0.15m), CacheWrite(3.75m)),
            new("gemini-4-hydrogen", Regional(1.50m), Regional(7.50m), Regional(0.075m), CacheWrite(1.875m)),
            new("gemini-4-carbon", Regional(decemberRateApplies ? 4m : 2m), Regional(decemberRateApplies ? 20m : 10m), Regional(decemberRateApplies ? 0.20m : 0.10m)),
            new("gemini-4-argon", Regional(decemberRateApplies ? 4m : 2m), Regional(decemberRateApplies ? 20m : 10m), Regional(decemberRateApplies ? 0.20m : 0.10m)),
            new("gemini-3.8-flash-cyber", Regional(1.50m), Regional(7.50m), Regional(0.15m)),
            new("gemini-3.8-flash", Regional(newYearRateApplies ? 1.50m : 0.75m), Regional(newYearRateApplies ? 7.50m : 3.75m), Regional(newYearRateApplies ? 0.15m : 0.075m)),
            new("gemini-3.7-flash", Regional(newYearRateApplies ? 1.50m : 0.75m), Regional(newYearRateApplies ? 7.50m : 3.75m), Regional(newYearRateApplies ? 0.15m : 0.075m)),
            new("gemini-3.6-flash", Regional(newYearRateApplies ? 1.50m : 0.75m), Regional(newYearRateApplies ? 7.50m : 3.75m), Regional(newYearRateApplies ? 0.15m : 0.075m)),
            new("gemini-3.5-flash", Regional(1.50m), Regional(9m), Regional(0.15m)),
            new("gemini-3.5-flash-lite", Regional(0.30m), Regional(2.50m), Regional(0.03m)),
            new("gemini-3.1-flash-lite", Regional(0.25m), Regional(1.50m), Regional(0.025m)),
            GlobalTiered("gemini-3.1-pro-preview", 2m, 12m, 0.20m, 4m, 18m, 0.40m),
            Tiered("gemini-2.5-pro", 1.25m, 10m, 0.125m, 2.50m, 15m, 0.25m),
            new("gemini-2.5-flash", 0.30m, 2.50m, 0.03m),
            new("gemini-2.5-flash-lite", 0.10m, 0.40m, 0.01m),
            new("gemini-2.0-flash", 0.15m, 0.60m),
            new("gemini-2.0-flash-lite", 0.075m, 0.30m),
            new("gemini-3-flash-preview", 0.50m, 3.00m, 0.05m),
            new("gemini-embedding-001", 0.15m, 0m),
            new("gemini-embedding-2", 0.20m, 0m),
            new("gemini-embedding-2-preview", 0.20m, 0m),
            new("text-embedding-004", 0.025m, 0m),
            new("text-embedding-005", 0.025m, 0m)
        };

        if (decemberRateApplies)
        {
            // These model variants are listed with the December 1, 2026 rate
            // start on Google's price page; do not publish a current rate early.
            pricing.Add(new("gemini-4-carbon-cyber-permissive", Regional(4m), Regional(20m), Regional(0.20m)));
            pricing.Add(new("gemini-4-argon-cyber-permissive", Regional(4m), Regional(20m), Regional(0.20m)));
        }

        return pricing;
    }
}
