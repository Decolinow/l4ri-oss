using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Deterministic title/keyword suggestions with no LLM cost: title comes
/// from the first Markdown-style heading or falls back to the file name;
/// keywords come from term-frequency over the extracted text, minus
/// stopwords, numeric-only tokens, and duplicates.
/// </summary>
public sealed partial class HeuristicMetadataSuggestionService : IMetadataSuggestionService
{
    private const int MinKeywords = 5;
    private const int MaxKeywordsCap = 12;
    private const int MinKeywordLength = 3;
    private const int ShortContentThreshold = 200;
    private const int MaxTitleLength = 150;

    /// <inheritdoc />
    public RagMetadataSuggestionResult Suggest(
        string fileName,
        string extractedText,
        int maxKeywords,
        bool llmAvailable)
    {
        var text = extractedText ?? string.Empty;
        var warnings = new List<string>();

        var title = ExtractTitle(text, fileName);
        var keywords = ExtractKeywords(text, Math.Clamp(maxKeywords, MinKeywords, MaxKeywordsCap));

        if (string.IsNullOrWhiteSpace(text) || text.Trim().Length < ShortContentThreshold)
        {
            warnings.Add("The extracted content is short; title and keyword suggestions may be limited.");
        }

        if (keywords.Count == 0)
        {
            warnings.Add("No relevant keywords were found in the content.");
        }

        var suggestions = new RagMetadataSuggestions(
            title,
            keywords,
            SuggestedDescription: null,
            DescriptionSource: RagDescriptionSource.None,
            LlmAvailable: llmAvailable);
        return new RagMetadataSuggestionResult(suggestions, warnings);
    }

    private static string ExtractTitle(string text, string fileName)
    {
        var headingMatch = HeadingRegex().Match(text);
        var raw = headingMatch.Success
            ? headingMatch.Groups["text"].Value
            : Path.GetFileNameWithoutExtension(fileName);

        var normalized = WhitespaceRegex().Replace(raw, " ").Trim();
        normalized = normalized.Trim('#', '-', '_', '.', ':', ' ');
        if (normalized.Length == 0)
        {
            normalized = Path.GetFileNameWithoutExtension(fileName);
        }

        return normalized.Length > MaxTitleLength
            ? normalized[..MaxTitleLength].TrimEnd()
            : normalized;
    }

    private static IReadOnlyList<string> ExtractKeywords(string text, int maxKeywords)
    {
        var frequency = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var display = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var position = 0;

        foreach (Match match in TokenRegex().Matches(text))
        {
            var token = match.Value;
            if (token.Length < MinKeywordLength
                || NumericTokenRegex().IsMatch(token)
                || Stopwords.Contains(token))
            {
                continue;
            }

            frequency[token] = frequency.GetValueOrDefault(token) + 1;
            if (!display.ContainsKey(token))
            {
                display[token] = token;
                order[token] = position++;
            }
        }

        return frequency
            .OrderByDescending(entry => entry.Value)
            .ThenBy(entry => order[entry.Key])
            .Take(maxKeywords)
            .Select(entry => display[entry.Key])
            .ToArray();
    }

    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        // English
        "the", "and", "for", "are", "but", "not", "you", "all", "any", "can",
        "her", "was", "one", "our", "out", "day", "get", "has", "him", "his",
        "how", "man", "new", "now", "old", "see", "two", "way", "who", "boy",
        "did", "its", "let", "put", "say", "she", "too", "use", "with", "this",
        "that", "from", "have", "will", "your", "what", "when", "which", "their",
        "there", "these", "those", "been", "being", "were", "into", "than",
        "then", "them", "they", "some", "such", "only", "over", "also", "each",
        "more", "most", "other", "about", "after", "before", "between", "both",
        "here", "just", "like", "should", "would", "could", "does", "doing",
        // Portuguese
        "que", "para", "com", "uma", "por", "mais", "como", "mas", "seu", "sua",
        "ele", "ela", "eles", "elas", "isso", "essa", "esse", "esta", "este",
        "das", "dos", "nos", "nas", "não", "sim", "sem", "sob", "sobre", "entre",
        "quando", "onde", "quem", "qual", "quais", "muito", "muita", "todo",
        "toda", "todos", "todas", "ser", "estar", "ter", "fazer", "pelo",
        "pela", "pelos", "pelas", "aos", "aos", "num", "numa", "são", "foi",
        "foram", "está", "estão", "também", "até", "já", "ainda", "apenas"
    };

    [GeneratedRegex(@"^\s{0,3}#{1,6}\s+(?<text>.+)$", RegexOptions.Multiline)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}'-]*")]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"^[\p{N}'-]+$")]
    private static partial Regex NumericTokenRegex();
}
