using System.Globalization;
using System.Text;

namespace Lari.AI.Runtime.Guardrails;

/// <summary>
/// Reduces a text to the form deny lists and injection patterns are matched against: no invisible characters, no accents, look-alike
/// letters written as Latin, lower case, single spaces. It keeps the position of every folded character in the original.
/// </summary>
internal sealed class GuardrailTextFolding
{
    private static readonly Dictionary<char, char> LookAlikes = new()
    {
        ['а'] = 'a', ['е'] = 'e', ['о'] = 'o', ['р'] = 'p', ['с'] = 'c', ['у'] = 'y', ['х'] = 'x', ['і'] = 'i', ['ј'] = 'j',
        ['ѕ'] = 's', ['ԁ'] = 'd', ['ո'] = 'n', ['һ'] = 'h', ['ԛ'] = 'q', ['ԝ'] = 'w',
        ['α'] = 'a', ['ο'] = 'o', ['ρ'] = 'p', ['ν'] = 'v', ['ι'] = 'i', ['κ'] = 'k', ['τ'] = 't', ['υ'] = 'u',
    };

    private readonly List<int> _starts;
    private readonly List<int> _ends;

    private GuardrailTextFolding(string text, List<int> starts, List<int> ends)
    {
        Text = text;
        _starts = starts;
        _ends = ends;
    }

    public string Text { get; }

    public static bool IsInvisible(int codePoint) => codePoint is 0x00AD or 0x180E or (>= 0x200B and <= 0x200F)
        or (>= 0x202A and <= 0x202E) or (>= 0x2060 and <= 0x2064) or (>= 0x2066 and <= 0x2069) or 0xFEFF or (>= 0xE0000 and <= 0xE007F);

    public static bool IsLookAlike(char character) => LookAlikes.ContainsKey(char.ToLowerInvariant(character));

    public static GuardrailTextFolding Fold(string source)
    {
        var folded = new StringBuilder(source.Length);
        var starts = new List<int>(source.Length);
        var ends = new List<int>(source.Length);
        var index = 0;
        foreach (var rune in source.EnumerateRunes())
        {
            var start = index;
            // An unpaired surrogate is enumerated as U+FFFD and takes one character of the source.
            index += rune.Value == 0xFFFD ? 1 : rune.Utf16SequenceLength;
            if (IsInvisible(rune.Value))
            {
                continue;
            }

            foreach (var character in rune.ToString().Normalize(NormalizationForm.FormKD))
            {
                if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
                {
                    continue;
                }

                var lower = char.ToLowerInvariant(character);
                var mapped = char.IsWhiteSpace(lower) ? ' ' : LookAlikes.GetValueOrDefault(lower, lower);
                if (mapped == ' ' && folded.Length > 0 && folded[^1] == ' ')
                {
                    ends[^1] = index;
                    continue;
                }

                folded.Append(mapped);
                starts.Add(start);
                ends.Add(index);
            }
        }

        return new GuardrailTextFolding(folded.ToString(), starts, ends);
    }

    /// <summary>The part of the original that the folded range came from.</summary>
    public (int Start, int Length) Source(int start, int length)
        => (_starts[start], _ends[start + length - 1] - _starts[start]);
}
