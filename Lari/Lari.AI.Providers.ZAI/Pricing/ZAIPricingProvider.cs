using System.Globalization;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.ZAI.Configuration;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Providers.ZAI.Pricing;

/// <summary>
/// Official Z.ai token-price seed in USD per 1M tokens. Z.ai's compatible
/// <c>/models</c> endpoint does not publish prices, so the price list is seeded
/// from the official pricing page and can be overridden with
/// <c>Modules:zai:Pricing:&lt;model&gt;:{Input,Output,CacheRead,CacheWrite}</c>.
/// Seed values were checked on 2026-11-23. Unknown models remain unpriced.
/// </summary>
public sealed class ZAIPricingProvider : IPricingProvider
{
    private readonly IReadOnlyList<ModelPricing> _pricing;

    /// <summary>
    /// Builds the price list once: the built-in seed, overridden by <c>Modules:zai:Pricing:{model}</c> entries of
    /// <paramref name="configuration"/>. An entry needs valid non-negative <c>Input</c> and <c>Output</c> values or it is ignored; an
    /// entry for a seeded model replaces its prices but keeps the seed cache prices and tiers where the entry gives none.
    /// </summary>
    /// <param name="options">The settings; required but not otherwise used.</param>
    /// <param name="httpClient">Not used: Z.ai publishes no prices through its API. Kept for registration compatibility.</param>
    /// <param name="configuration">The configuration that holds the optional price overrides.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public ZAIPricingProvider(
        ZAIOptions options,
        HttpClient? httpClient = null,
        IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Keep the HttpClient constructor parameter for DI/source compatibility;
        // pricing is not available from Z.ai's model-list endpoint.
        _ = httpClient;

        var pricing = DefaultPricing.ToDictionary(item => item.ModelName, StringComparer.OrdinalIgnoreCase);
        var pricingSection = configuration?.GetSection("Modules:zai:Pricing");
        foreach (var configured in pricingSection?.GetChildren()
            .Select(Read).OfType<ModelPricing>() ?? [])
        {
            pricing[configured.ModelName] = pricing.TryGetValue(configured.ModelName, out var seed)
                ? configured with
                {
                    PricePer1MCacheRead = configured.PricePer1MCacheRead ?? seed.PricePer1MCacheRead,
                    PricePer1MCacheWrite = configured.PricePer1MCacheWrite ?? seed.PricePer1MCacheWrite,
                    Tiers = configured.Tiers ?? seed.Tiers
                }
                : configured;
        }

        _pricing = pricing.Values.ToArray();
    }

    /// <summary>The provider name, <c>zai</c>.</summary>
    public string ProviderName => "zai";

    /// <summary>Finds the price of one model in the seeded and overridden list, matching the model name case-insensitively. No network call is made.</summary>
    /// <param name="modelId">The Z.ai model id.</param>
    /// <param name="cancellationToken">Not used.</param>
    /// <returns>The pricing, or <see langword="null"/> for a model that is not in the list (unpriced).</returns>
    public Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
        => Task.FromResult(_pricing.FirstOrDefault(item =>
            item.ModelName.Equals(modelId, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Returns every entry of the seeded and overridden price list. No network call is made.</summary>
    /// <param name="cancellationToken">Not used.</param>
    /// <returns>The pricing entries, in no particular order.</returns>
    public Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IEnumerable<ModelPricing>>(_pricing);

    private static ModelPricing? Read(IConfigurationSection section)
    {
        var input = Decimal(section["Input"]);
        var output = Decimal(section["Output"]);
        if (input is null || output is null || input < 0 || output < 0)
        {
            return null;
        }

        return new ModelPricing(
            section.Key,
            input.Value,
            output.Value,
            Decimal(section["CacheRead"]),
            Decimal(section["CacheWrite"]));
    }

    private static decimal? Decimal(string? value)
        => decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;

    // Source: https://docs.z.ai/guides/overview/pricing
    private static readonly ModelPricing[] DefaultPricing =
    [
        new("glm-5.4", 1.40m, 4.40m, 0.26m, 0m),
        new("glm-5.3", 1.40m, 4.40m, 0.26m, 0m),
        new("glm-5.3-flash", 0.15m, 0.50m, 0.03m, 0m),
        new("glm-5.3-flashx", 0.37m, 1.25m, 0.075m, 0m),
        new("glm-5.3-flashx-legal", 0.37m, 1.25m, 0.075m, 0m),
        new("glm-5.2", 1.40m, 4.40m, 0.26m, 0m),
        new("glm-5.1", 1.40m, 4.40m, 0.26m, 0m),
        new("glm-5", 1m, 3.20m, 0.20m, 0m),
        new("glm-4.7", 0.60m, 2.20m, 0.11m, 0m),
        new("glm-4.6", 0.60m, 2.20m, 0.11m, 0m),
        new("glm-4.7-flashx", 0.07m, 0.40m, 0.01m, 0m),
        new("glm-4.5", 0.60m, 2.20m, 0.11m, 0m),
        new("glm-4.5-x", 2.20m, 8.90m, 0.45m, 0m),
        new("glm-4.5-air", 0.20m, 1.10m, 0.03m, 0m),
        new("glm-4.5-airx", 1.10m, 4.50m, 0.22m, 0m),
        new("glm-4-32b-0414-128k", 0.10m, 0.10m),
        new("glm-4.7-flash", 0m, 0m, 0m, 0m),
        new("glm-4.5-flash", 0m, 0m, 0m, 0m),
        new("glm-4.6v", 0.30m, 0.90m, 0.05m, 0m),
        new("glm-ocr", 0.03m, 0.03m),
        new("glm-4.6v-flashx", 0.04m, 0.40m, 0.004m, 0m),
        new("glm-4.5v", 0.60m, 1.80m, 0.11m, 0m),
        new("glm-4.6v-flash", 0m, 0m, 0m, 0m)
    ];
}
