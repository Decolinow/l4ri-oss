namespace Lari.AI.Core.Memory.Domain;

/// <summary>The language the full-text memory tier analyses text in.</summary>
public enum MemoryFullTextLanguage
{
    /// <summary>No language analysis: words are matched as written (case-insensitive), with no stemming, stop words or accent folding.</summary>
    Simple = 0,

    /// <summary>English analysis: stemming, stop words and accent folding.</summary>
    English = 1,

    /// <summary>Portuguese (Brazil and Portugal): accents are ignored, plurals are folded and common stop words are dropped.</summary>
    Portuguese = 2
}

/// <summary>
/// The host setting of the full-text memory tier (<c>Memory:FullText:Language</c>): <c>simple</c> (the default), <c>english</c> or
/// <c>portuguese</c>. It is a setting of the host, not of a policy: the index of the database is built for one language, so every tenant of
/// the host shares it. With <c>english</c> or <c>portuguese</c> a query ignores accents (<c>acao</c> finds <c>ação</c> and the reverse),
/// folds plurals (<c>cachorros</c> finds <c>cachorro</c>) and drops stop words. Changing the language of a host that already holds memories
/// rebuilds the index (PostgreSQL and MongoDB) on the next start; the memories themselves are not touched.
/// </summary>
public sealed class MemoryFullTextOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Memory:FullText";
    /// <summary>Configuration key of the language.</summary>
    public const string LanguageKey = "Memory:FullText:Language";

    /// <summary><c>simple</c>, <c>english</c> or <c>portuguese</c> (case-insensitive).</summary>
    public string Language { get; set; } = "simple";

    /// <summary>
    /// <see cref="Language"/> parsed; <see cref="MemoryFullTextLanguage.Simple"/> when it is not recognised.
    /// </summary>
    public MemoryFullTextLanguage ParsedLanguage => Parse(Language) ?? MemoryFullTextLanguage.Simple;

    /// <summary>Creates options for <paramref name="language"/>.</summary>
    public static MemoryFullTextOptions For(MemoryFullTextLanguage language)
        => new() { Language = language.ToString().ToLowerInvariant() };

    /// <summary>
    /// Parses a language name (case-insensitive). A null or empty value is <see cref="MemoryFullTextLanguage.Simple"/>; an unknown name returns <c>null</c>.
    /// </summary>
    public static MemoryFullTextLanguage? Parse(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            null or "" or "simple" => MemoryFullTextLanguage.Simple,
            "english" => MemoryFullTextLanguage.English,
            "portuguese" => MemoryFullTextLanguage.Portuguese,
            _ => null
        };

    /// <summary>Throws <see cref="InvalidOperationException"/> naming the key and the accepted values, so a wrong value stops the host at start.</summary>
    public void Validate()
    {
        if (Parse(Language) is null)
        {
            throw new InvalidOperationException(
                $"{LanguageKey} is '{Language}', which is not a supported language. Use one of: simple, english, portuguese.");
        }
    }
}
