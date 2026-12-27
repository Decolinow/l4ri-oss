using Lari.AI.Core.Billing.Catalog;

namespace Lari.AI.Core.Billing.Domain;

/// <summary>Reads an <see cref="EmbeddingPricingOverride"/> in the shapes billing uses.</summary>
public static class PricingOverrideMapping
{
    /// <summary>The kind of the override; rows stored before kinds existed are embedding overrides.</summary>
    public static string KindOf(EmbeddingPricingOverride value)
        => string.IsNullOrWhiteSpace(value.Kind) ? PricingKinds.Embedding : value.Kind;

    /// <summary>Every price of the override keyed by <see cref="PricingUnits"/>, the input price included.</summary>
    public static IReadOnlyDictionary<string, decimal> Prices(EmbeddingPricingOverride value)
    {
        var prices = new Dictionary<string, decimal>(value.UnitPrices ?? new Dictionary<string, decimal>(), StringComparer.Ordinal);
        var kind = KindOf(value);
        if ((kind is PricingKinds.Chat or PricingKinds.Embedding) && !prices.ContainsKey(PricingUnits.Per1MInputTokens))
        {
            prices[PricingUnits.Per1MInputTokens] = value.PricePer1M;
        }

        return prices;
    }

    /// <summary>
    /// The token price the cost calculator uses, or <c>null</c> when the override does not price tokens (a media model)
    /// or a chat override has no output price. The override replaces the whole table price: a cache rate left blank is
    /// billed at the input rate and the table's long-context tiers do not apply.
    /// </summary>
    public static ModelPricing? ToModelPricing(EmbeddingPricingOverride value)
    {
        var kind = KindOf(value);
        if (kind is not (PricingKinds.Chat or PricingKinds.Embedding)) return null;
        var prices = Prices(value);
        if (!prices.TryGetValue(PricingUnits.Per1MInputTokens, out var input)) return null;
        decimal output = 0m;
        if (kind == PricingKinds.Chat && !prices.TryGetValue(PricingUnits.Per1MOutputTokens, out output)) return null;

        var tiers = value.Tiers?
            .Where(tier => tier.Prices.ContainsKey(PricingUnits.Per1MInputTokens)
                && tier.Prices.ContainsKey(PricingUnits.Per1MOutputTokens))
            .OrderBy(tier => tier.MinimumPromptTokens)
            .Select(tier => new ModelPricingTier(
                tier.MinimumPromptTokens,
                tier.Prices[PricingUnits.Per1MInputTokens],
                tier.Prices[PricingUnits.Per1MOutputTokens],
                Optional(tier.Prices, PricingUnits.Per1MCacheReadTokens),
                Optional(tier.Prices, PricingUnits.Per1MCacheWriteTokens),
                Optional(tier.Prices, PricingUnits.Per1MCacheWrite1hTokens)))
            .ToArray();

        return new ModelPricing(
            value.ModelName,
            input,
            output,
            Optional(prices, PricingUnits.Per1MCacheReadTokens),
            Optional(prices, PricingUnits.Per1MCacheWriteTokens),
            string.IsNullOrWhiteSpace(value.Currency) ? "USD" : value.Currency,
            tiers is { Length: > 0 } ? tiers : null,
            Optional(prices, PricingUnits.Per1MCacheWrite1hTokens));
    }

    private static decimal? Optional(IReadOnlyDictionary<string, decimal> prices, string unit)
        => prices.TryGetValue(unit, out var price) ? price : null;
}

/// <summary>
/// Compares model ids the way usage recording names them: case-insensitive, ignoring a vendor prefix
/// (<c>anthropic/</c>) but never an inference-profile prefix (<c>global.</c>, <c>us.</c>, <c>eu.</c>, ...): <c>us.x</c>,
/// <c>global.x</c> and <c>x</c> are different models to billing, because the provider prices them differently. So an
/// override entered as <c>anthropic/claude-haiku-5-5</c> applies to <c>claude-haiku-5-5</c>, and one on
/// <c>global.amazon.nova-2-lite-v1:0</c> to that id only.
/// </summary>
public static class PricingModelKeys
{
    private static readonly string[] RegionPrefixes = ["global.", "us-gov.", "us.", "eu.", "apac.", "jp.", "au.", "ca."];

    private static readonly string[] GeographicPrefixes = ["us.", "eu.", "apac.", "jp.", "au.", "ca."];

    /// <summary>
    /// The id without a geographic inference-profile prefix (<c>us.</c>, <c>eu.</c>, <c>apac.</c>, <c>jp.</c>, <c>au.</c>, <c>ca.</c>), or
    /// <c>null</c> when the id has none. The <c>global.</c> and <c>us-gov.</c> profiles are priced on their own and are never reduced.
    /// </summary>
    public static string? WithoutGeographicPrefix(string? modelId)
    {
        var id = (modelId ?? string.Empty).Trim();
        foreach (var prefix in GeographicPrefixes)
        {
            if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && id.Length > prefix.Length) return id[prefix.Length..];
        }

        return null;
    }

    private static readonly System.Text.RegularExpressions.Regex DateSuffix = new(
        @"(?:[-@]\d{8}|-\d{4}-\d{2}-\d{2})$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// The id without a trailing release date (<c>-20251001</c>, <c>-2025-10-01</c> or <c>@20251001</c>), or <c>null</c>
    /// when the id has none.
    /// </summary>
    public static string? WithoutDateSuffix(string? modelId)
    {
        var id = (modelId ?? string.Empty).Trim();
        var match = DateSuffix.Match(id);
        return match.Success && match.Index > 0 ? id[..match.Index] : null;
    }

    /// <summary>Exact (case-insensitive) match of the whole id.</summary>
    public const int Exact = 3;

    /// <summary>Same inference-profile prefix (or none on both) and same model after the vendor prefix is ignored.</summary>
    public const int SameRegion = 2;

    private static (string Region, string Model) Split(string? modelId)
    {
        var id = (modelId ?? string.Empty).Trim().ToLowerInvariant();
        // Only the first segment is a vendor: ids such as fal's alibaba/wan-3.0/image-to-video keep the rest of their path, so
        // two models that end in the same word never match each other.
        var slash = id.IndexOf('/');
        if (slash > 0 && slash < id.Length - 1) id = id[(slash + 1)..];
        foreach (var prefix in RegionPrefixes)
        {
            if (id.StartsWith(prefix, StringComparison.Ordinal) && id.Length > prefix.Length)
            {
                return (prefix, id[prefix.Length..]);
            }
        }

        return (string.Empty, id);
    }

    /// <summary>
    /// How well an override's model id fits the model id a call used: <see cref="Exact"/>, <see cref="SameRegion"/> or 0
    /// (no match). Inference-profile prefixes must be equal (both absent counts): providers price <c>global.</c>,
    /// geographic profiles and the bare id differently, so one override never reprices another variant. The best rank
    /// wins when several overrides fit.
    /// </summary>
    public static int Rank(string? overrideModel, string? usedModel)
    {
        var left = (overrideModel ?? string.Empty).Trim();
        var right = (usedModel ?? string.Empty).Trim();
        if (left.Length == 0 || right.Length == 0) return 0;
        if (left.Equals(right, StringComparison.OrdinalIgnoreCase)) return Exact;
        var (leftRegion, leftModel) = Split(left);
        var (rightRegion, rightModel) = Split(right);
        if (leftModel != rightModel) return 0;
        return leftRegion == rightRegion ? SameRegion : 0;
    }

    /// <summary>True when <see cref="Rank"/> finds a match.</summary>
    public static bool Matches(string? overrideModel, string? usedModel) => Rank(overrideModel, usedModel) > 0;
}
