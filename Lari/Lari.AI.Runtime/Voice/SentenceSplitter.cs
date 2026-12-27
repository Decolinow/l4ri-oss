namespace Lari.AI.Runtime.Voice;

/// <summary>Splits text into the sentences a speech engine reads one at a time, knowing Brazilian Portuguese abbreviations.</summary>
public static class SentenceSplitter
{
    /// <summary>The longest sentence returned; a longer one is broken at a pause or a space.</summary>
    public const int MaxSentenceCharacters = 200;

    // Written before a name, a number or the rest of the phrase, so their period never ends a sentence.
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "sr", "sra", "srs", "sras", "srta", "dr", "dra", "drs", "prof", "profa", "eng", "exmo", "exma", "ilmo", "ilma",
        "sto", "sta", "av", "al", "pça", "pç", "rod", "nº", "núm", "pág", "págs", "p", "ex", "art", "arts", "cap",
        "vol", "fig", "obs", "aprox", "tel", "cel", "gen", "cia", "vs", "mr", "mrs", "ms"
    };

    /// <summary>The sentences of <paramref name="text"/> in order, trimmed. A line break always ends a sentence.</summary>
    public static IReadOnlyList<string> Split(string? text)
    {
        var sentences = new List<string>();
        foreach (var line in (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var start = 0;
            for (var index = 0; index < line.Length; index++)
            {
                if (line[index] is not ('.' or '!' or '?' or '…'))
                    continue;

                var end = index + 1;
                while (end < line.Length && line[end] is '.' or '!' or '?' or '…' or '"' or '\'' or ')' or '”' or '»')
                    end++;

                // "1.500", "lari.ai": a mark with no space after it is part of the word.
                if (end < line.Length && !char.IsWhiteSpace(line[end]))
                    continue;
                if (line[index] == '.' && IsAbbreviation(line, start, index, end))
                    continue;

                Add(sentences, line[start..end]);
                start = end;
                index = end - 1;
            }

            Add(sentences, line[start..]);
        }

        return sentences;
    }

    private static bool IsAbbreviation(string line, int start, int period, int end)
    {
        var wordStart = period;
        while (wordStart > start && char.IsLetter(line[wordStart - 1]))
            wordStart--;
        var word = line[wordStart..period];
        if (word.Length == 0)
            return false;
        if (Abbreviations.Contains(word))
            return true;
        // An initial, as in "J. Silva".
        if (word.Length == 1 && char.IsUpper(word[0]))
            return true;

        // "etc." and similar end a sentence only when the next word starts one.
        var next = end;
        while (next < line.Length && char.IsWhiteSpace(line[next]))
            next++;
        return next < line.Length && char.IsLower(line[next]);
    }

    private static void Add(List<string> sentences, string sentence)
    {
        var rest = sentence.Trim();
        while (rest.Length > MaxSentenceCharacters)
        {
            var window = rest.AsSpan(0, MaxSentenceCharacters);
            var cut = window.LastIndexOfAny(';', ',', ':') + 1;
            if (cut < MaxSentenceCharacters / 2)
                cut = window.LastIndexOf(' ');
            if (cut <= 0)
                cut = MaxSentenceCharacters;
            sentences.Add(rest[..cut].TrimEnd());
            rest = rest[cut..].TrimStart();
        }

        // Punctuation alone has nothing to say.
        if (rest.Any(char.IsLetterOrDigit))
            sentences.Add(rest);
    }
}
