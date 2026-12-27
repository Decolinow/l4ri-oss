using System.Globalization;
using System.Text;
using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Runtime.Retrieval;

/// <summary>
/// The terms of a query that carry meaning for lexical matching: accents removed, lowercase, without the function words of
/// English, Portuguese and Spanish and without one-letter terms. Shared by the heuristic reranker and the automatic memory recall.
/// </summary>
internal static class QueryTerms
{
    /// <summary>Lowercases and removes the accents: <c>Ação</c> becomes <c>acao</c>.</summary>
    public static string Fold(string text)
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

    /// <summary>Whether the folded term is a function word.</summary>
    public static bool IsStopWord(string foldedTerm) => StopWords.Contains(foldedTerm);

    /// <summary>The distinct meaningful terms of <paramref name="text"/>, folded; empty when there are none.</summary>
    public static HashSet<string> Significant(string? text)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in LexicalTokenizer.Tokenize(text))
        {
            var folded = Fold(token);
            if (folded.Length >= 2 && !StopWords.Contains(folded))
            {
                terms.Add(folded);
            }
        }

        return terms;
    }

    /// <summary>
    /// <paramref name="text"/> without its function words, the other words kept as typed (accents included) and in order. A text with
    /// no other word is returned as it is.
    /// </summary>
    public static string WithoutStopWords(string text)
    {
        var kept = LexicalTokenizer.Words(text).Distinct(StringComparer.OrdinalIgnoreCase).Where(token => !StopWords.Contains(Fold(token))).ToList();
        return kept.Count == 0 ? text : string.Join(' ', kept);
    }

    /// <summary>Every distinct term of <paramref name="text"/>, folded, function words included; used on the document side of a match.</summary>
    public static HashSet<string> All(string? text)
        => LexicalTokenizer.Tokenize(text).Select(Fold).ToHashSet(StringComparer.Ordinal);
}
