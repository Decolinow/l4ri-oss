namespace Lari.AI.Core.Identity.Domain;

/// <summary>
/// The display preferences of one user in one tenant (theme, density, chat display, text size, motion, send key, regional
/// format, time zone). A flat map of whitelisted keys to whitelisted values (see <see cref="UserPreferencesPolicy"/>); it never
/// carries a secret. Keyed by tenant and user, so a user in two tenants has two documents.
/// </summary>
public sealed record UserPreferences(
    string TenantId,
    string UserId,
    IReadOnlyDictionary<string, string> Values,
    DateTimeOffset UpdatedAt);

/// <summary>
/// The whitelist of preference keys and values the API accepts. Any other key
/// or value is refused, so the document can hold nothing but display choices and stays far below <see cref="MaxDocumentBytes"/>.
/// </summary>
public static class UserPreferencesPolicy
{
    /// <summary>The largest request body the preferences route accepts.</summary>
    public const int MaxDocumentBytes = 4096;

    /// <summary>The key of the interface language a user picked.</summary>
    public const string LanguageKey = "language";

    /// <summary>The language of a user who never picked one.</summary>
    public const string DefaultLanguage = "pt-BR";

    /// <summary>
    /// Keys starting with this are the person's WhatsApp notice choices. A save that does not name one keeps the stored value,
    /// so the screen of the display preferences does not reset them.
    /// </summary>
    public const string WhatsAppKeyPrefix = "whatsapp";

    /// <summary>
    /// Keys starting with this are the person's memory choices (see <see cref="Memory.Domain.MemoryUserChoices"/>); a save that
    /// does not name one keeps the stored value.
    /// </summary>
    public const string MemoryKeyPrefix = "memory";

    private static readonly string[] OnOff = ["on", "off"];

    private static readonly string[] Hours =
        [.. Enumerable.Range(0, 24).Select(hour => hour.ToString(System.Globalization.CultureInfo.InvariantCulture))];

    private static readonly string[] Locales =
        ["tenant", "en-US", "en-GB", "pt-BR", "pt-PT", "es-ES", "fr-FR", "de-DE", "it-IT", "ja-JP"];

    private static readonly Dictionary<string, string[]> Allowed = new(StringComparer.Ordinal)
    {
        ["theme"] = ["system", "light", "dark"],
        ["density"] = ["compact", "default", "comfortable"],
        ["chatDisplayMode"] = ["default", "debug"],
        ["messageTextSize"] = ["small", "default", "large"],
        ["motion"] = ["system", "on", "off"],
        ["sendMode"] = ["enter", "modifier"],
        ["language"] = [DefaultLanguage, "en-US"],
        ["locale"] = Locales,
        ["timeZone"] = ["tenant", "browser"],
        ["whatsappNoticeApprovals"] = OnOff,
        ["whatsappNoticeReviews"] = OnOff,
        ["whatsappNoticeSpend"] = OnOff,
        ["whatsappNoticeVideos"] = OnOff,
        ["whatsappNoticeVideoReady"] = OnOff,
        ["whatsappNoticeDigest"] = OnOff,
        ["whatsappNoticeFailures"] = OnOff,
        ["whatsappQuietHours"] = OnOff,
        ["whatsappQuietStart"] = Hours,
        ["whatsappQuietEnd"] = Hours,
        ["consoleNoticeApprovals"] = OnOff,
        ["consoleNoticeFailures"] = OnOff,
        ["consoleNoticeVideoReady"] = OnOff,
        [Memory.Domain.MemoryUserChoices.PausedKey] = OnOff
    };

    /// <summary>The accepted keys.</summary>
    public static IReadOnlyCollection<string> Keys => Allowed.Keys;

    /// <summary>
    /// Validates a document: every key must be in the whitelist and every value one of its allowed values. Returns the error
    /// message for the first violation, or null when the document is valid.
    /// </summary>
    public static string? Validate(IReadOnlyDictionary<string, string?>? document)
    {
        if (document is null)
        {
            return "The preferences document is required.";
        }

        foreach (var (key, value) in document)
        {
            if (key.StartsWith(Memory.Domain.MemoryUserChoices.ExcludedPrefix, StringComparison.Ordinal)
                && Memory.Domain.MemoryUserChoices.IsSessionId(key[Memory.Domain.MemoryUserChoices.ExcludedPrefix.Length..])
                && value == "on")
            {
                continue;
            }

            if (!Allowed.TryGetValue(key, out var values))
            {
                return $"Unknown preference '{Truncate(key)}'.";
            }

            if (value is null || Array.IndexOf(values, value) < 0)
            {
                return $"Invalid value for preference '{key}'. Allowed: {string.Join(", ", values)}.";
            }
        }

        return null;
    }

    private static string Truncate(string key) => key.Length <= 40 ? key : key[..40] + "...";
}
