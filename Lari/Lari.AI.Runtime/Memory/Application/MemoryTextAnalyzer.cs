using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Runtime.Retrieval;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>
/// Turns text into the terms the in-process full-text tier compares. <see cref="MemoryFullTextLanguage.Simple"/> keeps the words as
/// written. For <see cref="MemoryFullTextLanguage.English"/> and <see cref="MemoryFullTextLanguage.Portuguese"/> the text is lowercased,
/// stripped of accents, cleared of common stop words and its plurals are folded, so <c>acao</c> and <c>ação</c>, or <c>cachorros</c> and
/// <c>cachorro</c>, are the same term. The folding is light on purpose (no full stemmer): the database backends use the stemmer of the
/// database, this one only has to agree with itself on the query and on the memory.
/// </summary>
public sealed partial class MemoryTextAnalyzer
{
    private static readonly HashSet<string> EnglishStopWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "but", "by", "for", "from", "has", "have", "he", "her", "his", "i", "in", "is", "it",
        "its", "me", "my", "of", "on", "or", "our", "she", "so", "that", "the", "their", "them", "then", "there", "they", "this", "to",
        "was", "we", "were", "what", "when", "where", "which", "who", "will", "with", "you", "your", "s"
    };

    // Written without accents: the words are compared after the folding.
    private static readonly HashSet<string> PortugueseStopWords = new(StringComparer.Ordinal)
    {
        "a", "ao", "aos", "as", "com", "como", "da", "das", "de", "dela", "dele", "do", "dos", "e", "ela", "ele", "em", "entre", "era",
        "essa", "esse", "esta", "este", "eu", "foi", "ha", "isso", "isto", "ja", "mais", "mas", "me", "meu", "minha", "na", "nas", "nao",
        "no", "nos", "o", "os", "ou", "para", "pela", "pelo", "por", "qual", "quando", "que", "se", "sem", "seu", "sua", "sao", "tem",
        "um", "uma", "uns", "umas", "voce"
    };

    private readonly MemoryFullTextLanguage _language;

    /// <summary>Creates the analyzer for the language.</summary>
    public MemoryTextAnalyzer(MemoryFullTextLanguage language) => _language = language;

    /// <summary>The language of the analysis.</summary>
    public MemoryFullTextLanguage Language => _language;

    /// <summary>The distinct terms of <paramref name="text"/>; empty when it holds none.</summary>
    public HashSet<string> Terms(string? text)
    {
        if (_language == MemoryFullTextLanguage.Simple)
        {
            return LexicalTokenizer.Tokenize(text);
        }

        var terms = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(text))
        {
            return terms;
        }

        var stopWords = _language == MemoryFullTextLanguage.Portuguese ? PortugueseStopWords : EnglishStopWords;
        foreach (Match match in Word().Matches(FoldAccents(text)))
        {
            var word = match.Value;
            if (stopWords.Contains(word))
            {
                continue;
            }

            terms.Add(_language == MemoryFullTextLanguage.Portuguese ? StemPortuguese(word) : StemEnglish(word));
        }

        return terms;
    }

    /// <summary>Lowercases and removes the accents: <c>Ação</c> becomes <c>acao</c>.</summary>
    public static string FoldAccents(string text)
    {
        var decomposed = text.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(character);
            }
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    private static string StemPortuguese(string word)
    {
        if (word.Length <= 3)
        {
            return word;
        }

        if (word.EndsWith("oes", StringComparison.Ordinal) || word.EndsWith("aes", StringComparison.Ordinal))
        {
            return word[..^3] + "ao";
        }

        if (word.EndsWith("ais", StringComparison.Ordinal))
        {
            return word[..^3] + "al";
        }

        if (word.EndsWith("res", StringComparison.Ordinal) || word.EndsWith("zes", StringComparison.Ordinal))
        {
            return word[..^2];
        }

        if (word.EndsWith("ns", StringComparison.Ordinal))
        {
            return word[..^2] + "m";
        }

        return word.EndsWith('s') ? word[..^1] : word;
    }

    private static string StemEnglish(string word)
    {
        if (word.Length <= 3)
        {
            return word;
        }

        if (word.EndsWith("ies", StringComparison.Ordinal) && word.Length > 4)
        {
            return word[..^3] + "y";
        }

        if (word.EndsWith("sses", StringComparison.Ordinal)
            || word.EndsWith("xes", StringComparison.Ordinal)
            || word.EndsWith("zes", StringComparison.Ordinal)
            || word.EndsWith("ches", StringComparison.Ordinal)
            || word.EndsWith("shes", StringComparison.Ordinal))
        {
            return word[..^2];
        }

        return word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) ? word[..^1] : word;
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.Compiled)]
    private static partial Regex Word();
}
