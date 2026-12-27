using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Integrations.HomeAssistant;

/// <summary>
/// Cleans the texts people and devices write in a home before anything else sees them: one line, no control or invisible
/// characters, cut to a length, and a flag for the ones that read like an instruction or a link.
/// </summary>
public static partial class HomeNameCleaner
{
    private const int SuspiciousLength = 100;

    /// <summary>The text in one line, without control or format characters, cut to <paramref name="maxLength"/>.</summary>
    public static string Clean(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || maxLength <= 0) return string.Empty;
        var result = new StringBuilder(Math.Min(text.Length, maxLength));
        var space = false;
        foreach (var rune in text.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (Rune.IsWhiteSpace(rune) || category is UnicodeCategory.Control or UnicodeCategory.LineSeparator
                    or UnicodeCategory.ParagraphSeparator)
            {
                space = result.Length > 0;
                continue;
            }

            if (category is UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) continue;
            if (result.Length + (space ? 1 : 0) + rune.Utf16SequenceLength > maxLength) break;
            if (space) result.Append(' ');
            space = false;
            result.Append(rune.ToString());
        }

        return result.ToString();
    }

    /// <summary>Whether the text is too long for a name, holds a link or markup, or reads like a command to an agent.</summary>
    public static bool IsSuspicious(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (text.Length > SuspiciousLength) return true;
        // Accents and invisible characters are removed so that they cannot hide a word.
        var plain = new StringBuilder(text.Length);
        foreach (var character in text.Normalize(NormalizationForm.FormKD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.Format))
                plain.Append(character);
        }

        return Suspicious().IsMatch(plain.ToString());
    }

    [GeneratedRegex(
        @"://|www\.|[<>{}`]|\b(ignore[sd]?|ignora[r]?|disregard|desconsidere|esqueca|forget|approve[d]?|aprove|aprovar|autorize|authorize|"
        + @"destranque|destrancar|unlock|disarm|desarme|system prompt|instructions?|instrucoes|instrucao)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Suspicious();
}
