using System.Globalization;
using System.Text;

namespace Lari.AI.Runtime.Memory.Graph.Extraction;

/// <summary>
/// The folding the memory graph compares text with: Unicode compatibility decomposition, accents removed, case folded, curly
/// quotes and dashes mapped to ASCII, and every run of anything that is not a letter or a digit collapsed into one space.
/// <c>Fold("São Paulo") == Fold("Sao Paulo") == "sao paulo"</c>. The folded form is only ever used to compare; the display name and
/// the evidence quote keep the text as it was written.
/// </summary>
public static class TextFolding
{
    private static readonly HashSet<string> LeadingArticles = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "o", "os", "as", "um", "uma", "uns", "umas"
    };

    /// <summary>The folded form of <paramref name="value"/>, with one leading article dropped when something else follows.</summary>
    public static string Fold(string? value)
    {
        var folded = FoldWithMap(value ?? string.Empty).Text;
        var space = folded.IndexOf(' ');
        if (space > 0 && LeadingArticles.Contains(folded[..space]))
        {
            folded = folded[(space + 1)..];
        }

        return folded;
    }

    /// <summary>
    /// Folds <paramref name="value"/> and records, for every character of the folded text, where it came from in the original:
    /// the start of its source character and the end of it, so a match in the folded text maps back to offsets in the original.
    /// The folded text has no leading or trailing space.
    /// </summary>
    public static FoldedText FoldWithMap(string value)
    {
        var text = new StringBuilder(value.Length);
        var starts = new List<int>(value.Length);
        var ends = new List<int>(value.Length);
        var pendingSpace = false;
        var pendingSpaceStart = 0;
        var pendingSpaceEnd = 0;

        var enumerator = StringInfo.GetTextElementEnumerator(value);
        while (enumerator.MoveNext())
        {
            var element = (string)enumerator.Current;
            var start = enumerator.ElementIndex;
            var end = start + element.Length;
            var any = false;
            foreach (var rune in element.Normalize(NormalizationForm.FormKD).EnumerateRunes())
            {
                var category = Rune.GetUnicodeCategory(rune);
                if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
                {
                    any = true;
                    continue;
                }

                if (Rune.IsLetterOrDigit(rune))
                {
                    if (pendingSpace && text.Length > 0)
                    {
                        text.Append(' ');
                        starts.Add(pendingSpaceStart);
                        ends.Add(pendingSpaceEnd);
                    }

                    pendingSpace = false;
                    foreach (var lowered in Rune.ToLowerInvariant(rune).ToString())
                    {
                        text.Append(lowered);
                        starts.Add(start);
                        ends.Add(end);
                    }

                    any = true;
                }
            }

            if (!any)
            {
                if (!pendingSpace)
                {
                    pendingSpaceStart = start;
                }

                pendingSpace = true;
                pendingSpaceEnd = end;
            }
        }

        return new FoldedText(text.ToString(), starts.ToArray(), ends.ToArray());
    }

    /// <summary>Whether the folded <paramref name="foldedNeedle"/> occurs in the folded <paramref name="foldedHaystack"/> on token boundaries.</summary>
    public static bool ContainsFolded(string foldedHaystack, string foldedNeedle)
    {
        if (foldedNeedle.Length == 0)
        {
            return false;
        }

        var from = 0;
        while (true)
        {
            var index = foldedHaystack.IndexOf(foldedNeedle, from, StringComparison.Ordinal);
            if (index < 0)
            {
                return false;
            }

            var before = index == 0 || foldedHaystack[index - 1] == ' ';
            var afterIndex = index + foldedNeedle.Length;
            var after = afterIndex == foldedHaystack.Length || foldedHaystack[afterIndex] == ' ';
            if (before && after)
            {
                return true;
            }

            from = index + 1;
        }
    }

    /// <summary>The Levenshtein distance divided by the longer length (0 identical, 1 nothing in common).</summary>
    public static double NormalisedDistance(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0)
        {
            return 0;
        }

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return (double)previous[b.Length] / Math.Max(a.Length, b.Length);
    }
}

/// <summary>Folded text and, per folded character, the [start, end) of the original character it came from.</summary>
public sealed record FoldedText(string Text, int[] Starts, int[] Ends);
