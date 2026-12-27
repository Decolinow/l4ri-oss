using System.Text.RegularExpressions;

namespace Lari.AI.Runtime.Retrieval;

/// <summary>
/// Whole-word, case-insensitive tokenizer shared by lexical-scoring code paths
/// (<c>DefaultRagService.CalculateEnrichedScore</c>'s heading/term match ratios,
/// <c>HeuristicReranker</c>'s term-overlap boost).
///
/// naive <c>string.Contains</c> substring matching
/// produced false positives from partial-word collisions (query term "cat"
/// matching "category"/"concatenate") and false negatives from punctuation-attached
/// terms ("pricing?" never matching "pricing"). Tokenizing both sides into whole
/// words before comparing fixes both classes of error.
///
/// This still does not stem/lemmatize — "running" will not match "run" — that
/// remains a known limitation (would require a real NLP pipeline, out of scope
/// for a lightweight lexical signal).
/// </summary>
internal static partial class LexicalTokenizer
{
    [GeneratedRegex(@"[\p{L}\p{N}\p{M}]+", RegexOptions.Compiled)]
    private static partial Regex WordPattern();

    /// <summary>The words of <paramref name="text"/> in the order they appear, repeats included.</summary>
    public static IEnumerable<string> Words(string text)
        => WordPattern().Matches(text.Normalize(System.Text.NormalizationForm.FormC)).Select(m => m.Value);

    public static HashSet<string> Tokenize(string? text)
        => string.IsNullOrEmpty(text)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            // Composed form first, and combining marks stay inside the word: "cafe" + accent and "café" are the same
            // word, and a word of a script that builds letters from marks (Hindi, Thai) is not cut at each mark.
            : WordPattern().Matches(text.Normalize(System.Text.NormalizationForm.FormC))
                .Select(m => m.Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
