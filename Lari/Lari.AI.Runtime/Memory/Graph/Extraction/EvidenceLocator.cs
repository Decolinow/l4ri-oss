using Lari.AI.Core.Memory.Graph;

namespace Lari.AI.Runtime.Memory.Graph.Extraction;

/// <summary>
/// Finds the quote the model gave in the memory text. The code never trusts the quote and never trusts offsets from the model: it looks
/// for an exact (ordinal) substring first, then for a match after folding (case, accents, quotes, dashes, whitespace, punctuation), and
/// maps the match back to offsets in the original text. What is stored as evidence is the text of the memory at those offsets.
/// </summary>
public static class EvidenceLocator
{
    /// <summary>Shortest quote, in characters, accepted as evidence of a relation.</summary>
    public const int MinimumQuoteLength = 3;
    /// <summary>Longest quote, in characters, accepted as evidence.</summary>
    public const int MaximumQuoteLength = 240;

    /// <summary>The shortest quote accepted for an entity name: a two-letter name (PG, BH, NJ) is a whole token of the text.</summary>
    public const int MinimumNameQuoteLength = 2;

    /// <summary>
    /// The evidence for <paramref name="quote"/> in <paramref name="content"/>, or <see langword="null"/> when it is not there or its
    /// length is outside the limits. A quote that occurs more than once resolves to the first occurrence that contains every folded
    /// string of <paramref name="mustContain"/> (the endpoints of a relation), or to the first occurrence when none does.
    /// </summary>
    public static Evidence? Find(string content, string? quote, params string[] mustContain)
    {
        var foldedNeeds = mustContain.Select(TextFolding.Fold).Where(value => value.Length > 0).ToArray();
        return Locate(content, quote, MinimumQuoteLength, candidate => ContainsAll(candidate, foldedNeeds));
    }

    /// <summary>
    /// The evidence for the quote of an entity. Like <see cref="Find(string, string, string[])"/>, and a quote of only two characters (the name of a
    /// two-letter abbreviation: PG, BH, NJ) is accepted too, but only as a whole token of the text, in the case the model wrote it.
    /// </summary>
    public static Evidence? FindName(string content, string? quote, string name)
    {
        var foldedNeeds = new[] { TextFolding.Fold(name) }.Where(value => value.Length > 0).ToArray();
        return Locate(content, quote, MinimumNameQuoteLength, candidate => ContainsAll(candidate, foldedNeeds));
    }

    /// <summary>
    /// As <see cref="Find(string, string, string[])"/>, preferring the occurrence of the quote for which <paramref name="prefer"/> (given the quote text) is
    /// true; the first occurrence when none is.
    /// </summary>
    public static Evidence? Find(string content, string? quote, Func<string, bool> prefer)
        => Locate(content, quote, MinimumQuoteLength, candidate => prefer(TextFolding.FoldWithMap(candidate).Text));

    private static Evidence? Locate(string content, string? quote, int minimumLength, Func<string, bool> prefer)
    {
        if (string.IsNullOrEmpty(content) || quote is null)
        {
            return null;
        }

        var trimmed = quote.Trim();
        if (trimmed.Length < minimumLength || trimmed.Length > MaximumQuoteLength)
        {
            return null;
        }

        // A quote below the general minimum is a bare name: letters and digits only, a whole token, exact text, no folded fallback.
        var bareName = trimmed.Length < MinimumQuoteLength;
        if (bareName && !trimmed.All(char.IsLetterOrDigit))
        {
            return null;
        }

        // 1. Exact.
        Evidence? firstExact = null;
        var from = 0;
        while (from <= content.Length - trimmed.Length)
        {
            var index = content.IndexOf(trimmed, from, StringComparison.Ordinal);
            if (index < 0)
            {
                break;
            }

            var wholeToken = (index == 0 || !char.IsLetterOrDigit(content[index - 1]))
                && (index + trimmed.Length == content.Length || !char.IsLetterOrDigit(content[index + trimmed.Length]));
            if (!bareName || wholeToken)
            {
                var candidate = new Evidence(content.Substring(index, trimmed.Length), index, index + trimmed.Length, GroundingKind.Exact);
                firstExact ??= candidate;
                if (prefer(candidate.Quote))
                {
                    return candidate;
                }
            }

            from = index + 1;
        }

        if (firstExact is not null || bareName)
        {
            return firstExact;
        }

        // 2. Folded.
        var foldedQuote = TextFolding.FoldWithMap(trimmed).Text;
        if (foldedQuote.Length < MinimumQuoteLength)
        {
            return null;
        }

        var foldedContent = TextFolding.FoldWithMap(content);
        Evidence? firstFolded = null;
        from = 0;
        while (from <= foldedContent.Text.Length - foldedQuote.Length)
        {
            var index = foldedContent.Text.IndexOf(foldedQuote, from, StringComparison.Ordinal);
            if (index < 0)
            {
                break;
            }

            var tokenBounded = (index == 0 || foldedContent.Text[index - 1] == ' ')
                && (index + foldedQuote.Length == foldedContent.Text.Length || foldedContent.Text[index + foldedQuote.Length] == ' ');
            if (tokenBounded)
            {
                var start = foldedContent.Starts[index];
                var end = foldedContent.Ends[index + foldedQuote.Length - 1];
                var candidate = new Evidence(content[start..end], start, end, GroundingKind.Normalised);
                firstFolded ??= candidate;
                if (prefer(candidate.Quote))
                {
                    return candidate;
                }
            }

            from = index + 1;
        }

        return firstFolded;
    }

    private static bool ContainsAll(string quote, string[] foldedNeeds)
    {
        if (foldedNeeds.Length == 0)
        {
            return true;
        }

        var folded = TextFolding.FoldWithMap(quote).Text;
        return foldedNeeds.All(need => TextFolding.ContainsFolded(folded, need));
    }
}
