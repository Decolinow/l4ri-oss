using System.Text;

namespace Lari.AI.Runtime.Voice;

/// <summary>
/// Collects the text of a reply as it streams and hands out the part that is complete enough to speak: whole sentences, never a
/// piece of a code block or of a table.
/// </summary>
public sealed class SpeakableTextBuffer
{
    private readonly StringBuilder _text = new();

    /// <summary>Adds a piece of the reply and returns the complete part, or <c>null</c> when there is none yet.</summary>
    public string? Append(string delta)
    {
        _text.Append(delta);
        var text = _text.ToString();
        var cut = LastCut(text);
        if (cut <= 0)
            return null;

        _text.Remove(0, cut);
        var ready = text[..cut];
        return string.IsNullOrWhiteSpace(ready) ? null : ready;
    }

    /// <summary>Everything still held, or <c>null</c> when there is nothing.</summary>
    public string? Flush()
    {
        var rest = _text.ToString();
        _text.Clear();
        return string.IsNullOrWhiteSpace(rest) ? null : rest;
    }

    // Cuts are only made outside code blocks, so what stays held always starts outside one.
    private static int LastCut(string text)
    {
        var cut = 0;
        var fenced = false;
        var lineStart = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text.AsSpan(index).StartsWith("```"))
            {
                fenced = !fenced;
                index += 2;
                continue;
            }

            if (text[index] == '\n')
            {
                if (!fenced && (!IsTableLine(text, lineStart) || TableEnded(text, index + 1)))
                    cut = index + 1;
                lineStart = index + 1;
                continue;
            }

            if (fenced || text[index] is not ('.' or '!' or '?' or '…') || IsTableLine(text, lineStart))
                continue;

            var end = index + 1;
            while (end < text.Length && text[end] is '"' or '\'' or ')' or '”' or '»')
                end++;
            if (end >= text.Length || text[end] is not (' ' or '\t') || IsListNumber(text, lineStart, index))
                continue;

            var next = end;
            while (next < text.Length && text[next] is ' ' or '\t')
                next++;
            var nextEnd = next;
            while (nextEnd < text.Length && !char.IsWhiteSpace(text[nextEnd]))
                nextEnd++;
            if (!text[next..nextEnd].Any(char.IsLetterOrDigit))
                continue;

            // The splitter knows abbreviations: the mark ends a sentence only when the next word starts another one.
            if (SentenceSplitter.Split(text[lineStart..nextEnd]).Count > SentenceSplitter.Split(text[lineStart..end]).Count)
                cut = end;
        }

        return cut;
    }

    private static bool IsTableLine(string text, int lineStart)
    {
        var index = lineStart;
        while (index < text.Length && text[index] is ' ' or '\t')
            index++;
        return index < text.Length && text[index] == '|';
    }

    private static bool TableEnded(string text, int nextLine)
    {
        var index = nextLine;
        while (index < text.Length && text[index] is ' ' or '\t')
            index++;
        return index < text.Length && text[index] != '|';
    }

    private static bool IsListNumber(string text, int lineStart, int period)
    {
        var digits = text.AsSpan(lineStart, period - lineStart).Trim();
        return digits.Length > 0 && !digits.ContainsAnyExceptInRange('0', '9');
    }
}
