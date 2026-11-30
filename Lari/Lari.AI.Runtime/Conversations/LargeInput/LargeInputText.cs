using System.Text;

namespace Lari.AI.Runtime.Conversations.LargeInput;

/// <summary>The copy of a long message the agent reads, with the numbers the notice reports.</summary>
public sealed record NormalizedInput(string Text, long Lines, bool Wrapped, int LinesPerRead);

/// <summary>
/// Prepares a long message for line-based reading. <c>read_file</c> reads whole lines and caps one result at 16,000 characters,
/// so every line is at most <c>maxLineCharacters</c> long (longer lines are wrapped, preferably at a space) and the number of
/// lines to ask for in one call is derived from the average line length.
/// </summary>
public static class LargeInputText
{
    /// <summary>The character budget used to size a read: below the 16,000 characters one tool result may carry.</summary>
    public const int ReadBudgetCharacters = 12_000;

    /// <summary>Most lines one read of the saved file asks for.</summary>
    public const int MaxLinesPerRead = 150;
    /// <summary>Fewest lines one read asks for.</summary>
    public const int MinLinesPerRead = 5;

    /// <summary>
    /// Normalizes the text and wraps lines longer than <paramref name="maxLineCharacters"/> (at least 50), preferably at a space.
    /// </summary>
    public static NormalizedInput Normalize(string text, int maxLineCharacters)
    {
        ArgumentNullException.ThrowIfNull(text);
        var maxLine = Math.Max(50, maxLineCharacters);
        var builder = new StringBuilder(text.Length + text.Length / maxLine + 16);
        long lines = 0;
        var wrapped = false;
        var position = 0;
        var length = text.Length;
        while (position < length)
        {
            var lineEnd = position;
            while (lineEnd < length && text[lineEnd] is not ('\n' or '\r')) lineEnd++;

            var segmentStart = position;
            while (lineEnd - segmentStart > maxLine)
            {
                var cut = segmentStart + maxLine;
                var floor = segmentStart + maxLine / 2;
                var breakAt = -1;
                for (var index = cut; index > floor; index--)
                {
                    if (char.IsWhiteSpace(text[index - 1])) { breakAt = index; break; }
                }

                if (breakAt < 0)
                {
                    breakAt = cut;
                    if (char.IsHighSurrogate(text[breakAt - 1])) breakAt--;
                }

                builder.Append(text, segmentStart, breakAt - segmentStart).Append('\n');
                lines++;
                wrapped = true;
                segmentStart = breakAt;
            }

            builder.Append(text, segmentStart, lineEnd - segmentStart);
            if (lineEnd < length)
            {
                builder.Append('\n');
                if (text[lineEnd] == '\r' && lineEnd + 1 < length && text[lineEnd + 1] == '\n') lineEnd++;
                lineEnd++;
            }

            lines++;
            position = lineEnd;
        }

        var normalized = builder.ToString();
        return new NormalizedInput(normalized, lines, wrapped, SuggestLinesPerRead(normalized.Length, lines));
    }

    /// <summary>How many lines one <c>read_file</c> call can return without reaching the 16,000-character cap, for text of this shape.</summary>
    public static int SuggestLinesPerRead(long characters, long lines)
    {
        if (lines <= 0) return MaxLinesPerRead;
        var perLine = (double)characters / lines + 12; // the line number prefix and the separators
        var suggested = (int)Math.Floor(ReadBudgetCharacters / perLine);
        return Math.Clamp(suggested, MinLinesPerRead, MaxLinesPerRead);
    }

    /// <summary>A rough token count, the same four characters per token the context budget assumes by default.</summary>
    public static long ApproximateTokens(long characters) => (characters + 3) / 4;
}
