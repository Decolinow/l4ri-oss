using Lari.AI.Core.Billing.Catalog;

namespace Lari.AI.Core.Billing.Domain;

/// <summary>
/// What one generation call consumed, in the quantities the media price units bill. A null member means "not known",
/// never zero: a price that needs it makes the call unpriced instead of free.
/// </summary>
/// <param name="Images">Images the call produced (not summed from per-image usage, which providers repeat on every image).</param>
/// <param name="InputImages">Reference or input images the call carried (zero when it had none).</param>
/// <param name="Seconds">Duration of the audio or video produced or processed, in seconds.</param>
/// <param name="Characters">Characters billed for speech synthesis.</param>
/// <param name="InputTokens">Input tokens the provider reported for the call.</param>
/// <param name="OutputTokens">Output tokens the provider reported (image or audio tokens for a media model).</param>
/// <param name="ThinkingTokens">Reasoning tokens billed on top of the output tokens.</param>
/// <param name="Requests">Provider requests the call made (one by default).</param>
/// <param name="Megapixels">Megapixels of the images the call produced (width x height / 1,000,000, summed); null when the size of any image is unknown.</param>
/// <param name="Variant">The normalized pricing variant the request asked for (resolution, audio, batch; see <c>MediaVariants</c>); the catalog variant it names prices the call. Null when the request names none.</param>
/// <param name="InputMegapixels">Megapixels of the reference or input images the call carried; null when the size of any of them is unknown.</param>
/// <param name="ComputeSeconds">Wall-clock seconds the operator's own hardware took for the call (queue wait included); measured for local providers only.</param>
public sealed record MediaUsageMeasure(
    int? Images = null,
    int? InputImages = null,
    decimal? Seconds = null,
    long? Characters = null,
    long? InputTokens = null,
    long? OutputTokens = null,
    long? ThinkingTokens = null,
    int Requests = 1,
    decimal? Megapixels = null,
    string? Variant = null,
    decimal? InputMegapixels = null,
    decimal? ComputeSeconds = null);

/// <summary>The cost of one media call: one line item per billed price unit, in one currency.</summary>
/// <param name="Source">Where the prices came from (<c>override</c> or <c>catalog</c>; see <c>PricingSources</c>).</param>
public sealed record MediaCost(IReadOnlyList<GenerationUsageLineItem> Items, string Currency, string Source)
{
    /// <summary>The sum of every line item.</summary>
    public decimal TotalCost => Items.Sum(item => item.TotalCost);
}

/// <summary>A media cost, or the reason the call could not be priced (never a zero cost).</summary>
public sealed record MediaCostResult(MediaCost? Cost, string? UnpricedReason)
{
    /// <summary>True when a cost was computed.</summary>
    public bool IsPriced => Cost is not null;

    /// <summary>A result with a cost.</summary>
    public static MediaCostResult Priced(MediaCost cost) => new(cost, null);

    /// <summary>A result without a cost; <paramref name="reason"/> says why it could not be priced.</summary>
    public static MediaCostResult Unpriced(string reason) => new(null, reason);
}

/// <summary>
/// The cost of a media call from a price list keyed by <see cref="PricingUnits"/>. The same formula prices a catalog
/// price and an administrator override, so overriding any unit of <see cref="PricingKindUnits"/> changes the cost:
/// <list type="bullet">
/// <item><c>per_image</c> x images; <c>per_input_image</c> x input images; <c>per_request</c> x requests.</item>
/// <item><c>per_megapixel</c> x output megapixels; <c>per_input_megapixel</c> x input megapixels (a call with no input image adds nothing).</item>
/// <item><c>per_1k_characters</c> x characters / 1,000.</item>
/// <item><c>per_second</c> x seconds, <c>per_minute</c> x seconds / 60, <c>per_hour</c> x seconds / 3,600.</item>
/// <item>Tokens, for a model billed by them: input tokens at the input rate, output tokens at the (image or audio) output
/// rate, reasoning tokens at the plain output rate. The rate of each kind is the first present of its chain (image: input
/// <c>per_1m_input_tokens</c> then <c>per_1m_image_input_tokens</c>, output <c>per_1m_image_output_tokens</c> then
/// <c>per_1m_output_tokens</c>; speech: output <c>per_1m_audio_output_tokens</c> then <c>per_1m_output_tokens</c>; transcription: input
/// <c>per_1m_audio_input_tokens</c> then <c>per_1m_input_tokens</c>).</item>
/// </list>
/// The first billing basis of the kind that the price list prices and the call has a quantity for is used; the additive
/// units (per request, per input image, per input megapixel) are added to it. A unit price the call cannot use, or a quantity the call does not
/// report, makes the whole call unpriced with a reason: a partial cost is never returned as the cost.
/// </summary>
public static class MediaCostFormula
{
    /// <summary>The price of a call, or the reason it cannot be priced.</summary>
    public static MediaCostResult Compute(
        string kind,
        string providerName,
        IReadOnlyDictionary<string, decimal> prices,
        string currency,
        string source,
        MediaUsageMeasure measure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        ArgumentNullException.ThrowIfNull(prices);
        ArgumentNullException.ThrowIfNull(measure);

        var items = new List<GenerationUsageLineItem>();
        string? reason = null;
        foreach (var basis in PricingKindUnits.Bases(kind))
        {
            if (!basis.Any(prices.ContainsKey)) continue;
            var attempt = new List<GenerationUsageLineItem>();
            var problem = Basis(kind, providerName, prices, currency, measure, basis, attempt);
            if (problem is null)
            {
                items.AddRange(attempt);
                reason = null;
                break;
            }

            reason ??= problem;
        }

        if (items.Count == 0 && PricingKindUnits.Bases(kind).Count > 0)
        {
            return MediaCostResult.Unpriced(reason ?? $"The price list has no unit a {kind} call can be billed by ({string.Join(", ", PricingKindUnits.For(kind).Order(StringComparer.Ordinal))}).");
        }

        foreach (var unit in PricingKindUnits.Additive(kind).Order(StringComparer.Ordinal))
        {
            if (!prices.TryGetValue(unit, out var price)) continue;
            if (unit == PricingUnits.PerInputMegapixel)
            {
                if (measure.InputImages == 0) continue;
                if (measure.InputMegapixels is not { } processed || processed <= 0)
                    return MediaCostResult.Unpriced($"The price has {unit} but the call did not report the pixel size of its input images.");
                items.Add(Line(kind, providerName, unit, processed, price, processed * price, currency));
                continue;
            }

            decimal? quantity = unit == PricingUnits.PerRequest ? measure.Requests : measure.InputImages;
            if (quantity is null) return MediaCostResult.Unpriced($"The price has {unit} but the call did not report how many input images it carried.");
            items.Add(Line(kind, providerName, unit, quantity.Value, price, quantity.Value * price, currency));
        }

        return items.Count == 0
            ? MediaCostResult.Unpriced($"The price list has no unit a {kind} call can be billed by ({string.Join(", ", PricingKindUnits.For(kind).Order(StringComparer.Ordinal))}).")
            : MediaCostResult.Priced(new MediaCost(items, currency, source));
    }

    private static string? Basis(
        string kind,
        string provider,
        IReadOnlyDictionary<string, decimal> prices,
        string currency,
        MediaUsageMeasure measure,
        IReadOnlySet<string> basis,
        List<GenerationUsageLineItem> items)
    {
        if (basis.Contains(PricingUnits.PerImage))
        {
            if (measure.Images is not { } images) return "The price is per image but the call did not report how many images it produced.";
            items.Add(Line(kind, provider, PricingUnits.PerImage, images, prices[PricingUnits.PerImage], images * prices[PricingUnits.PerImage], currency));
            return null;
        }

        if (basis.Contains(PricingUnits.PerMegapixel))
        {
            if (measure.Megapixels is not { } megapixels || megapixels <= 0) return "The price is per megapixel but the call did not report the pixel size of the images it produced.";
            items.Add(Line(kind, provider, PricingUnits.PerMegapixel, megapixels, prices[PricingUnits.PerMegapixel], megapixels * prices[PricingUnits.PerMegapixel], currency));
            return null;
        }

        if (basis.Contains(PricingUnits.Per1KCharacters))
        {
            if (measure.Characters is <= 0) return "The price is per 1K characters but the call reported zero characters billed.";
            if (measure.Characters is not { } characters) return "The price is per 1K characters but the call did not report the characters billed.";
            var units = characters / 1000m;
            items.Add(Line(kind, provider, PricingUnits.Per1KCharacters, units, prices[PricingUnits.Per1KCharacters], Round(characters * prices[PricingUnits.Per1KCharacters] / 1000m), currency));
            return null;
        }

        if (basis.Contains(PricingUnits.PerSecond))
        {
            var unit = basis.First(prices.ContainsKey);
            // Zero or less is how a client says it does not know the duration; it is never billed as a priced zero.
            if (measure.Seconds is <= 0) return $"The price is {unit} but the call reported a duration of zero or less.";
            if (measure.Seconds is not { } seconds) return $"The price is {unit} but the call did not report a duration.";
            var divisor = unit switch { PricingUnits.PerMinute => 60m, PricingUnits.PerHour => 3600m, _ => 1m };
            items.Add(Line(kind, provider, unit, seconds / divisor, prices[unit], Round(seconds * prices[unit] / divisor), currency));
            return null;
        }

        return Tokens(kind, provider, prices, currency, measure, items);
    }

    private static string? Tokens(
        string kind,
        string provider,
        IReadOnlyDictionary<string, decimal> prices,
        string currency,
        MediaUsageMeasure measure,
        List<GenerationUsageLineItem> items)
    {
        if (measure.InputTokens is null && measure.OutputTokens is null && measure.ThinkingTokens is null)
        {
            return "The price is per token but the provider reported no token usage for the call.";
        }

        string[] inputChain = kind == "transcription"
            ? [PricingUnits.Per1MAudioInputTokens, PricingUnits.Per1MInputTokens]
            : [PricingUnits.Per1MInputTokens, PricingUnits.Per1MImageInputTokens];
        string[] outputChain = kind switch
        {
            "image" => [PricingUnits.Per1MImageOutputTokens, PricingUnits.Per1MOutputTokens],
            "speech" => [PricingUnits.Per1MAudioOutputTokens, PricingUnits.Per1MOutputTokens],
            _ => [PricingUnits.Per1MOutputTokens]
        };
        var components = new (long? Tokens, string[] Chain)[]
        {
            (measure.InputTokens, inputChain),
            (measure.OutputTokens, outputChain),
            (measure.ThinkingTokens, [PricingUnits.Per1MOutputTokens, .. outputChain])
        };
        foreach (var (tokens, chain) in components)
        {
            if (tokens is null or 0) continue;
            var unit = chain.FirstOrDefault(prices.ContainsKey);
            if (unit is null) return $"The call used {tokens} tokens but the price list has none of {string.Join(", ", chain)}.";
            items.Add(Line(kind, provider, unit, tokens.Value / 1_000_000m, prices[unit], Round(tokens.Value * prices[unit] / 1_000_000m), currency));
        }

        return null;
    }

    private static GenerationUsageLineItem Line(string kind, string provider, string unit, decimal units, decimal unitCost, decimal total, string currency)
        => new($"{kind}:{unit}", provider, units, unitCost, Round(total), currency);

    private static decimal Round(decimal value) => decimal.Round(value, 8, MidpointRounding.AwayFromZero);
}
