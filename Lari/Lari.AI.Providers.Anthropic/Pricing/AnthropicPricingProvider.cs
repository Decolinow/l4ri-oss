using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Providers.Ports;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Providers.Anthropic.Pricing;

/// <summary>
/// Official Anthropic model-price seed (USD per 1M tokens), overlaid with
/// operator-configured entries from
/// <c>Modules:anthropic:Pricing:&lt;model&gt;:{Input,Output,CacheRead,CacheWrite,CacheWrite1h}</c>.
/// Anthropic's Models API returns available model IDs, not prices, so unknown
/// future models stay unpriced until this seed is updated or the operator adds
/// a price. Seed values were checked against the official pricing page on
/// 2026-11-23 (Claude Opus 5.6 and Sonnet 5.6 on 2026-12-22), including the aliases of the pre-4.6 models (<c>claude-sonnet-4-5</c>, <c>claude-haiku-4-5</c>,
/// <c>claude-opus-4-5</c>, <c>claude-opus-4-1</c>, <c>claude-opus-4</c>, <c>claude-sonnet-4</c>) that resolve to
/// the dated ids. <c>claude-mythos-preview</c> (limited access) is deliberately not seeded: an operator adds a
/// price under <c>Modules:anthropic:Pricing</c> when access is granted. <c>PricePer1MCacheWrite</c> is the 5-minute write price; <c>PricePer1MCacheWrite1h</c>
/// (twice the input price) prices writes made with the one-hour TTL (<c>CacheWrite1h</c> in the override).
/// </summary>
public sealed class AnthropicPricingProvider : IPricingProvider
{
    /// <summary>Cache read price as a fraction of the input price when neither override nor seed gives one: 0.1.</summary>
    public const decimal DefaultCacheReadMultiplier = 0.1m;
    /// <summary>5-minute cache write price as a multiple of the input price when neither override nor seed gives one: 1.25.</summary>
    public const decimal DefaultCacheWriteMultiplier = 1.25m;
    /// <summary>One-hour cache write price as a multiple of the input price when neither override nor seed gives one: 2.</summary>
    public const decimal DefaultCacheWrite1hMultiplier = 2m;

    private readonly IReadOnlyList<ModelPricing> _pricing;

    /// <summary>Builds the price list: the seed overlaid with the configured entries.</summary>
    /// <param name="configuration">Configuration read for <c>Modules:anthropic:Pricing</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="configuration"/> is null.</exception>
    public AnthropicPricingProvider(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var pricing = DefaultPricing.ToDictionary(
            item => item.ModelName,
            StringComparer.OrdinalIgnoreCase);
        foreach (var configured in configuration.GetSection("Modules:anthropic:Pricing").GetChildren()
            .Select(Read).OfType<ModelPricing>())
        {
            var hasSeed = pricing.TryGetValue(configured.ModelName, out var seed);
            pricing[configured.ModelName] = configured with
            {
                PricePer1MCacheRead = configured.PricePer1MCacheRead
                    ?? seed?.PricePer1MCacheRead
                    ?? configured.PricePer1MInput * DefaultCacheReadMultiplier,
                PricePer1MCacheWrite = configured.PricePer1MCacheWrite
                    ?? seed?.PricePer1MCacheWrite
                    ?? configured.PricePer1MInput * DefaultCacheWriteMultiplier,
                PricePer1MCacheWrite1h = configured.PricePer1MCacheWrite1h
                    ?? seed?.PricePer1MCacheWrite1h
                    ?? configured.PricePer1MInput * DefaultCacheWrite1hMultiplier,
                Tiers = configured.Tiers ?? (hasSeed ? seed!.Tiers : null)
            };
        }
        _pricing = pricing.Values.ToArray();
    }

    /// <inheritdoc/>
    public string ProviderName => "anthropic";

    /// <inheritdoc/>
    /// <remarks>Matches the model id case-insensitively; returns null for an unpriced model.</remarks>
    public Task<ModelPricing?> GetPricingAsync(string modelId, CancellationToken cancellationToken = default)
        => Task.FromResult(_pricing.FirstOrDefault(item =>
            item.ModelName.Equals(modelId, StringComparison.OrdinalIgnoreCase)));

    /// <inheritdoc/>
    public Task<IEnumerable<ModelPricing>> GetAllPricingAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IEnumerable<ModelPricing>>(_pricing);

    private static ModelPricing? Read(IConfigurationSection section)
    {
        var input = Decimal(section["Input"]);
        var output = Decimal(section["Output"]);
        // Incomplete entries are ignored so a typo cannot silently price a model at zero.
        if (input is null || output is null || input < 0 || output < 0) return null;
        return new ModelPricing(
            section.Key,
            input.Value,
            output.Value,
            Decimal(section["CacheRead"]),
            Decimal(section["CacheWrite"]),
            PricePer1MCacheWrite1h: Decimal(section["CacheWrite1h"]));
    }

    private static decimal? Decimal(string? value)
        => decimal.TryParse(value, System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    // Source: https://platform.claude.com/docs/en/about-claude/pricing
    // IDs follow the official API IDs from https://platform.claude.com/docs/en/models/overview.
    private static readonly ModelPricing[] DefaultPricing =
    [
        Standard("claude-fable-5-2", 8m, 40m, 0.20m, 10m),
        Standard("claude-mythos-5-2", 8m, 40m, 0.20m, 10m),
        Standard("claude-opus-5-6", 4m, 20m, 0.20m, 5m),
        Standard("claude-opus-5-5", 4m, 20m, 0.20m, 5m),
        Standard("claude-sonnet-5-6", 2m, 10m, 0.10m, 2.50m),
        Standard("claude-sonnet-5-5", 2m, 10m, 0.10m, 2.50m),
        new ModelPricing(
            "claude-haiku-5-5",
            0.10m,
            0.50m,
            0.01m,
            0.125m,
            Tiers:
            [
                // Anthropic charges all input and output tokens at the higher tier when the prompt
                // exceeds 100,000 tokens; the complete prompt includes cache reads and writes.
                new ModelPricingTier(100_001, 0.50m, 2.50m, 0.05m, 0.625m, 1.00m)
            ],
            PricePer1MCacheWrite1h: 0.20m),
        Standard("claude-fable-5-1", 10m, 50m, 0.25m, 12.50m),
        Standard("claude-mythos-5-1", 10m, 50m, 0.25m, 12.50m),
        Standard("claude-fable-5", 10m, 50m, 1m, 12.50m),
        Standard("claude-mythos-5", 10m, 50m, 1m, 12.50m),
        Standard("claude-opus-5", 5m, 25m, 0.50m, 6.25m),
        Standard("claude-opus-4-8", 5m, 25m, 0.50m, 6.25m),
        Standard("claude-opus-4-7", 5m, 25m, 0.50m, 6.25m),
        Standard("claude-opus-4-6", 5m, 25m, 0.50m, 6.25m),
        Standard("claude-opus-4-5-20251101", 5m, 25m, 0.50m, 6.25m),
        Standard("claude-opus-4-1-20250805", 15m, 75m, 1.50m, 18.75m),
        Standard("claude-opus-4-20250514", 15m, 75m, 1.50m, 18.75m),
        Standard("claude-sonnet-5", 2m, 10m, 0.20m, 2.50m),
        Standard("claude-sonnet-4-6", 3m, 15m, 0.30m, 3.75m),
        Standard("claude-sonnet-4-5-20250929", 3m, 15m, 0.30m, 3.75m),
        Standard("claude-sonnet-4-20250514", 3m, 15m, 0.30m, 3.75m),
        Standard("claude-haiku-4-5-20251001", 1m, 5m, 0.10m, 1.25m),
        // Aliases that resolve to the dated ids above (https://platform.claude.com/docs/en/models/overview:
        // for models before the 4.6 generation the alias is a pointer to the dated id). Same prices.
        Standard("claude-opus-4-5", 5m, 25m, 0.50m, 6.25m),
        Standard("claude-opus-4-1", 15m, 75m, 1.50m, 18.75m),
        Standard("claude-opus-4", 15m, 75m, 1.50m, 18.75m),
        Standard("claude-sonnet-4-5", 3m, 15m, 0.30m, 3.75m),
        Standard("claude-sonnet-4", 3m, 15m, 0.30m, 3.75m),
        Standard("claude-haiku-4-5", 1m, 5m, 0.10m, 1.25m)
    ];

    private static ModelPricing Standard(
        string model,
        decimal input,
        decimal output,
        decimal cacheRead,
        decimal cacheWrite)
        // One-hour cache writes are priced at twice the input price (pricing page, prompt caching).
        => new(model, input, output, cacheRead, cacheWrite, PricePer1MCacheWrite1h: input * 2m);
}
