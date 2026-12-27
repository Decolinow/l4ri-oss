namespace Lari.AI.Core.Billing.Catalog;

/// <summary>The fixed set of price units a catalog entry may use.</summary>
public static class PricingUnits
{
    /// <summary>Price per one million input tokens.</summary>
    public const string Per1MInputTokens = "per_1m_input_tokens";
    /// <summary>Price per one million output tokens.</summary>
    public const string Per1MOutputTokens = "per_1m_output_tokens";
    /// <summary>Price per one million tokens read from the prompt cache.</summary>
    public const string Per1MCacheReadTokens = "per_1m_cache_read_tokens";
    /// <summary>Price per one million tokens written to the prompt cache (default five-minute lifetime).</summary>
    public const string Per1MCacheWriteTokens = "per_1m_cache_write_tokens";
    /// <summary>Price per one million tokens written to the prompt cache with the one-hour lifetime.</summary>
    public const string Per1MCacheWrite1hTokens = "per_1m_cache_write_1h_tokens";
    /// <summary>Price per one million audio input tokens.</summary>
    public const string Per1MAudioInputTokens = "per_1m_audio_input_tokens";
    /// <summary>Price per one million audio output tokens.</summary>
    public const string Per1MAudioOutputTokens = "per_1m_audio_output_tokens";
    /// <summary>Price per one million image input tokens.</summary>
    public const string Per1MImageInputTokens = "per_1m_image_input_tokens";
    /// <summary>Price per one million image output tokens.</summary>
    public const string Per1MImageOutputTokens = "per_1m_image_output_tokens";
    /// <summary>Price per generated image.</summary>
    public const string PerImage = "per_image";
    /// <summary>Price per input image (for example an edit or reference image).</summary>
    public const string PerInputImage = "per_input_image";
    /// <summary>Price per megapixel of generated image.</summary>
    public const string PerMegapixel = "per_megapixel";
    /// <summary>Price per megapixel of input image, for an edit model that bills every processed megapixel.</summary>
    public const string PerInputMegapixel = "per_input_megapixel";
    /// <summary>Price per one thousand characters (speech synthesis).</summary>
    public const string Per1KCharacters = "per_1k_characters";
    /// <summary>Price per second of audio or video.</summary>
    public const string PerSecond = "per_second";
    /// <summary>Price per minute of audio or video.</summary>
    public const string PerMinute = "per_minute";
    /// <summary>Price per hour of audio or video.</summary>
    public const string PerHour = "per_hour";
    /// <summary>Price per request.</summary>
    public const string PerRequest = "per_request";

    /// <summary>Every unit a catalog file may use.</summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Per1MInputTokens, Per1MOutputTokens, Per1MCacheReadTokens, Per1MCacheWriteTokens, Per1MCacheWrite1hTokens,
        Per1MAudioInputTokens, Per1MAudioOutputTokens, Per1MImageInputTokens, Per1MImageOutputTokens,
        PerImage, PerInputImage, PerMegapixel, PerInputMegapixel, Per1KCharacters, PerSecond, PerMinute, PerHour, PerRequest
    };

    /// <summary>Units where an explicit zero is meaningful (a free cache) even for a priced model.</summary>
    public static IReadOnlySet<string> ZeroAllowed { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Per1MCacheReadTokens, Per1MCacheWriteTokens, Per1MCacheWrite1hTokens
    };
}

/// <summary>The kinds of model a catalog entry may describe.</summary>
public static class PricingKinds
{
    /// <summary>A language model that produces text. Chat entries are priced per token.</summary>
    public const string Chat = "chat";
    /// <summary>A model that produces embeddings. Embedding entries are priced per token.</summary>
    public const string Embedding = "embedding";

    /// <summary>
    /// Every kind a catalog file may use: <c>chat</c>, <c>embedding</c>, <c>image</c>, <c>speech</c>, <c>transcription</c>, <c>video</c>, <c>avatar</c>, <c>music</c>, <c>voice</c> and <c>other</c>.
    /// </summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        Chat, Embedding, "image", "speech", "transcription", "video", "avatar", "music", "voice", "other"
    };
}

/// <summary>One provider file of the pricing catalog, as stored on disk.</summary>
public sealed record PricingCatalogDocument(
    int SchemaVersion,
    string Provider,
    IReadOnlyList<string>? Aliases,
    string AsOf,
    string Currency,
    IReadOnlyList<string> Sources,
    string? Notes,
    IReadOnlyList<PricingCatalogEntry> Entries);

/// <summary>
/// A public list price for one model id. <c>Prices</c> is keyed by <see cref="PricingUnits"/>; it is empty when the
/// entry is <c>unverified</c> (the price could not be confirmed, so it resolves as unknown, never as zero).
/// </summary>
public sealed record PricingCatalogEntry(
    string Id,
    string DisplayName,
    string Kind,
    string Status,
    string? UnverifiedReason,
    bool Free,
    IReadOnlyDictionary<string, decimal> Prices,
    IReadOnlyList<PricingCatalogTier>? Tiers,
    IReadOnlyList<PricingCatalogVariant>? Variants,
    string? SourceUrl,
    string? AsOf,
    string? Notes,
    IReadOnlyList<PricingCatalogServiceTier>? ServiceTiers = null,
    string? EffectiveFrom = null,
    IReadOnlyList<PricingCatalogPriceVersion>? PriceHistory = null,
    IReadOnlyList<string>? Aliases = null,
    IReadOnlyList<PricingCatalogScheduledPrice>? ScheduledPrices = null)
{
    /// <summary>
    /// Value of <see cref="Status"/> for an entry whose prices were confirmed against the source.
    /// </summary>
    public const string Verified = "verified";
    /// <summary>
    /// Value of <see cref="Status"/> for an entry whose price could not be confirmed. Such an entry has no prices and resolves as unknown, never as free.
    /// </summary>
    public const string Unverified = "unverified";

    /// <summary>True when <see cref="Status"/> is <see cref="Verified"/>.</summary>
    public bool IsVerified => string.Equals(Status, Verified, StringComparison.Ordinal);
}

/// <summary>
/// The price of an entry in one service tier (<c>priority</c>, <c>flex</c> or <c>reserved</c>; the <c>default</c> tier is the
/// entry's own <c>prices</c>). A row that could not be verified has <c>status</c> <c>unverified</c>, a reason and no prices, and
/// resolves as unknown: a call served in that tier is recorded as unpriced, never at the standard rate.
/// </summary>
public sealed record PricingCatalogServiceTier(
    string Tier,
    string Status,
    string? UnverifiedReason,
    IReadOnlyDictionary<string, decimal> Prices,
    string? SourceUrl = null)
{
    /// <summary>True when the tier's <c>Status</c> is verified.</summary>
    public bool IsVerified => string.Equals(Status, PricingCatalogEntry.Verified, StringComparison.Ordinal);
}

/// <summary>An earlier price of an entry: the base prices that applied from <paramref name="EffectiveFrom"/> (<c>yyyy-MM-dd</c>) until the next version took over.</summary>
public sealed record PricingCatalogPriceVersion(string EffectiveFrom, IReadOnlyDictionary<string, decimal> Prices);

/// <summary>
/// An announced price of an entry: from <paramref name="EffectiveFrom"/> (<c>yyyy-MM-dd</c>, UTC) the base prices, and the variants when
/// given, replace the entry's own. Until that day it has no effect.
/// </summary>
public sealed record PricingCatalogScheduledPrice(
    string EffectiveFrom,
    IReadOnlyDictionary<string, decimal> Prices,
    IReadOnlyList<PricingCatalogVariant>? Variants = null);

/// <summary>Whole-request rates that apply once the prompt reaches <paramref name="MinimumPromptTokens"/>.</summary>
public sealed record PricingCatalogTier(long MinimumPromptTokens, IReadOnlyDictionary<string, decimal> Prices);

/// <summary>A documented alternative price point (batch, flex, resolution, region). Informational.</summary>
public sealed record PricingCatalogVariant(string Name, IReadOnlyDictionary<string, decimal> Prices);
