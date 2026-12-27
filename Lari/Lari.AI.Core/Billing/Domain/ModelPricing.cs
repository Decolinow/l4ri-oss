namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// The price of a chat model per one million tokens.
/// </summary>
/// <param name="ModelName">Model identifier the price applies to.</param>
/// <param name="PricePer1MInput">Price per one million input tokens.</param>
/// <param name="PricePer1MOutput">Price per one million output tokens.</param>
/// <param name="PricePer1MCacheRead">Price per one million cache-read tokens; <c>null</c> when the provider has none.</param>
/// <param name="PricePer1MCacheWrite">Price per one million cache-write tokens; <c>null</c> when the provider has none.</param>
/// <param name="Currency">ISO 4217 currency code. Defaults to USD.</param>
/// <param name="Tiers">Higher rates that apply when the prompt reaches a threshold; <c>null</c> for none.</param>
/// <param name="PricePer1MCacheWrite1h">Price of cache writes with the one-hour lifetime; <c>null</c> prices those tokens at the cache-write rate.</param>
/// <param name="EffectiveFrom">The first day this price applies; <c>null</c> when it has applied since before the catalog recorded dates.</param>
/// <param name="EarlierPrices">The prices this one replaced, each with its own <paramref name="EffectiveFrom"/>; <c>null</c> when the price never changed. See <see cref="AtDate"/>.</param>
/// <param name="ServiceTierPrices">The complete price of the same model per non-default service tier (priority, flex, reserved), keyed by tier name. A tier missing here has no known price; see <see cref="ForServiceTier"/>.</param>
public sealed record ModelPricing(
    string ModelName,
    decimal PricePer1MInput,
    decimal PricePer1MOutput,
    decimal? PricePer1MCacheRead = null,
    decimal? PricePer1MCacheWrite = null,
    string Currency = "USD",
    IReadOnlyList<ModelPricingTier>? Tiers = null,
    // Price of cache writes with the one-hour TTL. Null: those tokens are priced at the cache-write rate.
    decimal? PricePer1MCacheWrite1h = null,
    // The full price of the same model per non-default service tier (priority, flex, reserved), keyed by tier name.
    // A tier missing here has no known price: see ForServiceTier.
    IReadOnlyDictionary<string, ModelPricing>? ServiceTierPrices = null,
    DateOnly? EffectiveFrom = null,
    IReadOnlyList<ModelPricing>? EarlierPrices = null)
{
    /// <summary>
    /// The price that applied on <paramref name="day"/>: the version with the latest <see cref="EffectiveFrom"/> that is not after the day.
    /// A day before every dated version gets the oldest version; a price without history is returned as it is.
    /// </summary>
    public ModelPricing AtDate(DateOnly day)
    {
        if (EarlierPrices is not { Count: > 0 }) return this;
        var versions = new List<ModelPricing>(EarlierPrices.Count + 1) { this };
        versions.AddRange(EarlierPrices);
        var ordered = versions.OrderByDescending(version => version.EffectiveFrom ?? DateOnly.MinValue).ToList();
        var match = ordered.FirstOrDefault(version => (version.EffectiveFrom ?? DateOnly.MinValue) <= day) ?? ordered[^1];
        // The version the caller gets is a plain price; the history stays on the current one.
        return match;
    }

    /// <summary>
    /// The price that applies to a call the provider served in <paramref name="serviceTier"/>: this price for the default
    /// tier (a null or empty tier is the default), the tier's own price when one is known, and <c>null</c> otherwise.
    /// A tier without a price is never billed at the standard rate: the caller treats the call as unpriced.
    /// </summary>
    public ModelPricing? ForServiceTier(string? serviceTier)
    {
        var tier = PricingServiceTiers.Normalize(serviceTier);
        if (tier == PricingServiceTiers.Default) return this;
        return ServiceTierPrices is not null && ServiceTierPrices.TryGetValue(tier, out var price) ? price : null;
    }
}

/// <summary>
/// A price override that applies when a request's complete prompt reaches a
/// provider-defined context threshold. Providers commonly charge every input,
/// cached input, and output token at the higher tier once the prompt crosses
/// this threshold.
/// </summary>
public sealed record ModelPricingTier(
    long MinimumPromptTokens,
    decimal PricePer1MInput,
    decimal PricePer1MOutput,
    decimal? PricePer1MCacheRead = null,
    decimal? PricePer1MCacheWrite = null,
    decimal? PricePer1MCacheWrite1h = null);
