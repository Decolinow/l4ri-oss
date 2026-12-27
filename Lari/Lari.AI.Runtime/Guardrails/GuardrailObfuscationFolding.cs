using System.Text;

namespace Lari.AI.Runtime.Guardrails;

/// <summary>
/// Undoes the usual disguises on top of <see cref="GuardrailTextFolding"/>: single letters spelled out with one separator, digits and
/// symbols written for letters, and stretched letters. It keeps the position of every character in the original.
/// </summary>
internal sealed class GuardrailObfuscationFolding
{
    private const int MinSpelledLetters = 4;
    private const string Separators = " .-_*";

    private static readonly Dictionary<char, char> Substitutes = new()
    {
        ['0'] = 'o', ['1'] = 'i', ['3'] = 'e', ['4'] = 'a', ['5'] = 's', ['7'] = 't', ['@'] = 'a', ['$'] = 's',
    };

    private readonly GuardrailTextFolding _base;
    private readonly List<int> _first;
    private readonly List<int> _last;

    private GuardrailObfuscationFolding(GuardrailTextFolding folded, string text, List<int> first, List<int> last)
    {
        _base = folded;
        Text = text;
        _first = first;
        _last = last;
    }

    public string Text { get; }

    public static GuardrailObfuscationFolding Fold(GuardrailTextFolding folded)
    {
        var source = folded.Text;
        var text = new StringBuilder(source.Length);
        var positions = new List<int>(source.Length);
        for (var index = 0; index < source.Length;)
        {
            var end = SpelledEnd(source, index);
            if (end > index)
            {
                for (; index <= end; index += 2)
                {
                    text.Append(source[index]);
                    positions.Add(index);
                }

                index = end + 1;
                continue;
            }

            text.Append(source[index]);
            positions.Add(index++);
        }

        Substitute(text);

        var result = new StringBuilder(text.Length);
        var first = new List<int>(text.Length);
        var last = new List<int>(text.Length);
        for (var index = 0; index < text.Length;)
        {
            var next = index + 1;
            while (next < text.Length && text[next] == text[index])
            {
                next++;
            }

            if (next - index >= 3 && char.IsLetter(text[index]))
            {
                result.Append(text[index]);
                first.Add(positions[index]);
                last.Add(positions[next - 1]);
            }
            else
            {
                for (var at = index; at < next; at++)
                {
                    result.Append(text[at]);
                    first.Add(positions[at]);
                    last.Add(positions[at]);
                }
            }

            index = next;
        }

        return new GuardrailObfuscationFolding(folded, result.ToString(), first, last);
    }

    /// <summary>The part of the original that the folded range came from.</summary>
    public (int Start, int Length) Source(int start, int length)
        => _base.Source(_first[start], _last[start + length - 1] - _first[start] + 1);

    private static bool IsLetterLike(char character) => char.IsLetterOrDigit(character) || character is '@' or '$';

    private static bool IsAlone(string text, int index)
        => index < text.Length && IsLetterLike(text[index])
            && (index == 0 || !IsLetterLike(text[index - 1]))
            && (index + 1 == text.Length || !IsLetterLike(text[index + 1]));

    // The last letter of a spelled-out word that starts here, or -1. One separator throughout, so "a.b.c.d e" does not take the "e".
    private static int SpelledEnd(string text, int start)
    {
        if (!IsAlone(text, start) || start + 2 >= text.Length || !Separators.Contains(text[start + 1], StringComparison.Ordinal))
        {
            return -1;
        }

        var separator = text[start + 1];
        var end = start;
        var letters = 1;
        while (end + 2 < text.Length && text[end + 1] == separator && IsAlone(text, end + 2))
        {
            end += 2;
            letters++;
        }

        return letters >= MinSpelledLetters ? end : -1;
    }

    // Only in words that have a letter, so plain numbers stay numbers.
    private static void Substitute(StringBuilder text)
    {
        for (var start = 0; start < text.Length;)
        {
            var end = start;
            var letter = false;
            while (end < text.Length && IsLetterLike(text[end]))
            {
                letter |= char.IsLetter(text[end]);
                end++;
            }

            for (var at = start; letter && at < end; at++)
            {
                text[at] = Substitutes.GetValueOrDefault(text[at], text[at]);
            }

            start = Math.Max(end, start + 1);
        }
    }
}
