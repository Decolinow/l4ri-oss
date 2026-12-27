namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// How much each kind of input token counts against a token budget. A token read from the prompt cache costs a fraction of a normal
/// input token, so it counts for that fraction: <see cref="CacheReadWeight"/> is the price of a cache-read token divided by the price of
/// a normal input token. Cache writes and reasoning tokens keep counting in full. The weight comes from the price list of the model that
/// served the call (<see cref="WeightFor"/>); <see cref="CacheReadWeight"/> is the fallback for a model whose price list has no cache-read price.
/// </summary>
public static class TokenBudgetWeights
{
    /// <summary>
    /// The default weight of a cache-read token: 0.1, the usual cache-read price of the large providers (a tenth of the input price).
    /// </summary>
    public const decimal DefaultCacheReadWeight = 0.1m;

    private static volatile Weight _current = new(DefaultCacheReadWeight);

    private sealed record Weight(decimal Value);

    /// <summary>
    /// The weight of a cache-read token in a token budget, from 0 (free) to 1 (as a normal input token). Set from
    /// <c>Lari:Billing:CacheReadTokenWeight</c> when the billing services are registered.
    /// </summary>
    public static decimal CacheReadWeight => _current.Value;

    /// <summary>Sets <see cref="CacheReadWeight"/>; a value outside 0 to 1 throws.</summary>
    public static void Configure(decimal cacheReadWeight)
    {
        if (cacheReadWeight < 0m || cacheReadWeight > 1m)
        {
            throw new ArgumentOutOfRangeException(nameof(cacheReadWeight), cacheReadWeight, "The cache-read weight must be between 0 and 1.");
        }

        _current = new Weight(cacheReadWeight);
    }

    /// <summary>The weighted count of <paramref name="cacheReadTokens"/>, rounded up so that a cache read never counts as nothing by rounding.</summary>
    public static int WeightedCacheRead(int cacheReadTokens)
        => WeightedCacheRead(cacheReadTokens, null);

    /// <summary>
    /// The weighted count of <paramref name="cacheReadTokens"/> at <paramref name="weight"/> (the configured <see cref="CacheReadWeight"/>
    /// when null), rounded up so that a cache read never counts as nothing by rounding.
    /// </summary>
    public static int WeightedCacheRead(int cacheReadTokens, decimal? weight)
        => cacheReadTokens <= 0
            ? 0
            : (int)Math.Min(int.MaxValue, decimal.Ceiling(cacheReadTokens * Math.Clamp(weight ?? CacheReadWeight, 0m, 1m)));

    /// <summary>
    /// The weight of a cache-read token of the priced model: its cache-read price divided by its input price, never above 1. Null when the
    /// price list has no figure for it (no price, no cache-read price or no input price), so the caller falls back to <see cref="CacheReadWeight"/>.
    /// </summary>
    public static decimal? WeightFor(ModelPricing? pricing)
        => pricing is { PricePer1MCacheRead: { } cacheRead, PricePer1MInput: > 0m } && cacheRead >= 0m
            ? Math.Min(1m, cacheRead / pricing.PricePer1MInput)
            : null;
}
