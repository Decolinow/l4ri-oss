using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Core.Billing.Catalog;

/// <summary>
/// The pricing variant of a media request, as a short normalized text, and the rule that picks the catalog variant it is priced by.
/// A variant text is made of up to three parts joined by <c>+</c>, in this order: a resolution (<c>1080p</c>, <c>2k</c>, <c>0.5k</c>),
/// <c>audio</c> or <c>no-audio</c>, and <c>batch</c>. Examples: <c>1080p+audio</c>, <c>2k</c>, <c>1k+batch</c>, <c>no-audio</c>.
/// </summary>
/// <remarks>
/// Catalog variant names are free text, so a name is parsed with the same rules: it is selectable only when everything it says is a
/// resolution, audio or batch (plus the filler words <c>image</c>, <c>video</c>, <c>only</c>, <c>and</c>, <c>with</c>); a name that says anything
/// more (<c>upsampled</c>, <c>low</c>, <c>with input video</c>, <c>1080p text-to-video</c>) is a different product and is never selected from a request.
/// </remarks>
public static partial class MediaVariants
{
    /// <summary>The variant text of a request, or <see langword="null"/> when the request names none of resolution, audio or batch.</summary>
    /// <param name="resolution">The requested resolution: <c>1080p</c>, <c>2K</c>, <c>1920x1080</c> (read as its shorter side in pixels, <c>1080p</c>), ...; text that is not a resolution is ignored.</param>
    /// <param name="audio"><see langword="true"/> when the request asks for an audio track, <see langword="false"/> when it asks for none, <see langword="null"/> when it says nothing.</param>
    /// <param name="batch">True when the call is sent through the provider's batch processing.</param>
    public static string? For(string? resolution, bool? audio = null, bool batch = false)
    {
        var parsed = Parse(resolution ?? string.Empty);
        var key = new VariantKey(
            parsed.Resolutions.Count == 1 ? parsed.Resolutions : (IReadOnlyList<string>)[],
            audio,
            batch);
        return Format(key);
    }

    /// <summary>The normalized variant text of free text (a catalog variant name or a caller's text), or <see langword="null"/> when it names no resolution, audio or batch, or says anything more.</summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var key = Parse(text);
        return key.IsPlain ? Format(key) : null;
    }

    /// <summary>
    /// The catalog variant a request is priced by, or <see langword="null"/> when none fits (the entry's own prices apply). A variant fits when it is
    /// selectable (see the type remarks), lists the requested resolution (or none when the request has none), and has the same audio and batch setting
    /// as the request. When several fit, the one that lists the fewest resolutions wins, then the first in the catalog.
    /// </summary>
    public static PricingCatalogVariant? Select(IReadOnlyList<PricingCatalogVariant>? variants, string? requested)
    {
        if (variants is null || variants.Count == 0 || string.IsNullOrWhiteSpace(requested)) return null;
        var wanted = Parse(requested);
        if (wanted.Resolutions.Count > 1) return null;
        PricingCatalogVariant? best = null;
        var bestCount = int.MaxValue;
        foreach (var variant in variants)
        {
            var key = Parse(variant.Name);
            if (!key.IsPlain || key.Audio != wanted.Audio || key.Batch != wanted.Batch) continue;
            if (wanted.Resolutions.Count == 0 ? key.Resolutions.Count != 0 : !key.Resolutions.Contains(wanted.Resolutions[0], StringComparer.Ordinal)) continue;
            if (key.Resolutions.Count >= bestCount) continue;
            best = variant;
            bestCount = key.Resolutions.Count;
        }

        return best;
    }

    /// <summary>
    /// The price list of a request priced by a catalog variant: the variant's prices replace the entry's billing prices, and the additive units of the
    /// kind (per request, per input image) the variant does not state stay as the entry has them.
    /// </summary>
    public static IReadOnlyDictionary<string, decimal> Apply(
        string kind, IReadOnlyDictionary<string, decimal> entryPrices, PricingCatalogVariant variant)
    {
        var prices = new Dictionary<string, decimal>(variant.Prices, StringComparer.Ordinal);
        foreach (var unit in PricingKindUnits.Additive(kind))
        {
            if (!prices.ContainsKey(unit) && entryPrices.TryGetValue(unit, out var price)) prices[unit] = price;
        }

        return prices;
    }

    private static string? Format(VariantKey key)
    {
        var text = new StringBuilder();
        foreach (var part in new[]
        {
            key.Resolutions.Count == 1 ? key.Resolutions[0] : null,
            key.Audio switch { true => "audio", false => "no-audio", null => null },
            key.Batch ? "batch" : null
        })
        {
            if (part is null) continue;
            if (text.Length > 0) text.Append('+');
            text.Append(part);
        }

        return text.Length == 0 ? null : text.ToString();
    }

    private static VariantKey Parse(string text)
    {
        var rest = text.ToLowerInvariant().Replace('_', ' ').Replace('-', ' ').Replace('+', ' ');
        var wh = SizeRegex().Match(rest.Trim());
        if (wh.Success)
        {
            var shorter = Math.Min(int.Parse(wh.Groups[1].Value), int.Parse(wh.Groups[2].Value));
            return new VariantKey([$"{shorter}p"], null, false);
        }

        var resolutions = new List<string>();
        rest = ResolutionRegex().Replace(rest, match =>
        {
            var value = match.Groups[1].Value;
            var unit = match.Groups[2].Value;
            // Whole numbers lose a trailing ".0" so 2.0k and 2k are the same resolution.
            if (value.Contains('.')) value = value.TrimEnd('0').TrimEnd('.');
            var resolution = value + unit;
            if (!resolutions.Contains(resolution)) resolutions.Add(resolution);
            return " ";
        });

        bool? audio = null;
        rest = NoAudioRegex().Replace(rest, _ =>
        {
            audio = false;
            return " ";
        });
        rest = AudioRegex().Replace(rest, _ =>
        {
            audio ??= true;
            return " ";
        });
        var batch = false;
        rest = BatchRegex().Replace(rest, _ =>
        {
            batch = true;
            return " ";
        });
        var plain = (resolutions.Count > 0 || audio is not null || batch)
            && rest.Split([' ', '/', ',', '(', ')'], StringSplitOptions.RemoveEmptyEntries).All(word => Filler.Contains(word));
        return new VariantKey(resolutions, audio, batch) { IsPlain = plain };
    }

    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal) { "image", "video", "only", "and", "with" };

    private sealed record VariantKey(IReadOnlyList<string> Resolutions, bool? Audio, bool Batch)
    {
        public bool IsPlain { get; init; } = true;
    }

    [GeneratedRegex(@"^(\d{2,5})\s*x\s*(\d{2,5})$")]
    private static partial Regex SizeRegex();

    [GeneratedRegex(@"(?<![\w.])(\d+(?:\.\d+)?)\s*(k|p)(?![a-z0-9])")]
    private static partial Regex ResolutionRegex();

    [GeneratedRegex(@"\b(?:no|without)\s+audio\b|\bvideo\s+only\b")]
    private static partial Regex NoAudioRegex();

    [GeneratedRegex(@"\b(?:native\s+)?audio\b")]
    private static partial Regex AudioRegex();

    [GeneratedRegex(@"\bbatch\b")]
    private static partial Regex BatchRegex();
}
