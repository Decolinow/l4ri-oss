using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lari.AI.Providers.LocalGuard;

/// <summary>
/// Reads the <c>tokenizer.json</c> of a BPE model with byte fallback (the Gemma family): added tokens, the <c>Replace</c> and
/// <c>NFKC</c> normalizers, the <c>Metaspace</c> pre-tokenizer and the single-text template. A file that asks for anything
/// else is refused, so the model never reads ids other than the ones it was trained on.
/// </summary>
internal sealed class HuggingFaceBpeTokenizer
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private readonly Dictionary<string, int> _vocabulary = new(StringComparer.Ordinal);
    private readonly Dictionary<long, (int Rank, int Id)> _merges = [];
    private readonly List<Func<string, string>> _normalizers = [];
    private readonly List<(string Content, int Id, bool StripLeft, bool StripRight)> _added = [];
    private readonly List<int> _prefix = [];
    private readonly List<int> _suffix = [];
    private char? _replacement;
    private int _unknown = -1;
    private bool _fuseUnknown;

    private HuggingFaceBpeTokenizer()
    {
    }

    public static HuggingFaceBpeTokenizer Load(Stream stream)
    {
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var tokenizer = new HuggingFaceBpeTokenizer();
        tokenizer.ReadModel(root.GetProperty("model"));
        tokenizer.ReadNormalizer(Optional(root, "normalizer"));
        tokenizer.ReadPreTokenizer(Optional(root, "pre_tokenizer"));
        tokenizer.ReadAddedTokens(Optional(root, "added_tokens"));
        tokenizer.ReadTemplate(Optional(root, "post_processor"));
        return tokenizer;
    }

    /// <summary>The ids of <paramref name="text"/> with the template around them, at most <paramref name="maxTokens"/>.</summary>
    public long[] Encode(string text, int maxTokens)
    {
        var limit = Math.Max(0, maxTokens - _prefix.Count - _suffix.Count);
        var body = new List<int>();
        var start = 0;
        // Where each added token next appears, searched again only once the text has moved past it: -1 is nowhere else.
        var nextAt = new int[_added.Count];
        Array.Fill(nextAt, int.MinValue);
        while (start < text.Length && body.Count < limit)
        {
            // The added token that starts first; the longest of those that start there.
            var found = -1;
            (string Content, int Id, bool StripLeft, bool StripRight) token = (string.Empty, 0, false, false);
            for (var candidate = 0; candidate < _added.Count; candidate++)
            {
                var added = _added[candidate];
                var index = nextAt[candidate];
                if (index != -1 && index < start)
                {
                    index = nextAt[candidate] = text.IndexOf(added.Content, start, StringComparison.Ordinal);
                }

                if (index >= 0 && (found < 0 || index < found || (index == found && added.Content.Length > token.Content.Length)))
                {
                    (found, token) = (index, added);
                }
            }

            var end = found < 0 ? text.Length : found;
            var segment = text[start..end];
            if (found >= 0 && token.StripLeft)
            {
                segment = segment.TrimEnd();
            }

            EncodeSegment(segment, body, limit);
            if (found < 0)
            {
                break;
            }

            body.Add(token.Id);
            start = found + token.Content.Length;
            while (token.StripRight && start < text.Length && char.IsWhiteSpace(text[start]))
            {
                start++;
            }
        }

        return [.. _prefix, .. body.Take(limit), .. _suffix];
    }

    private void EncodeSegment(string segment, List<int> ids, int limit)
    {
        if (segment.Length == 0)
        {
            return;
        }

        // A lone surrogate is not text: NFKC would throw on it.
        var clean = new StringBuilder(segment.Length);
        foreach (var rune in segment.EnumerateRunes())
        {
            clean.Append(rune.ToString());
        }

        var normalized = clean.ToString();
        foreach (var normalize in _normalizers)
        {
            normalized = normalize(normalized);
        }

        if (normalized.Length == 0)
        {
            return;
        }

        if (_replacement is not { } mark)
        {
            EncodeWord(normalized, ids);
            return;
        }

        normalized = normalized.Replace(' ', mark);
        if (normalized[0] != mark)
        {
            normalized = mark + normalized;
        }

        for (var start = 0; start < normalized.Length && ids.Count < limit;)
        {
            var next = normalized.IndexOf(mark, start + 1);
            var end = next < 0 ? normalized.Length : next;
            EncodeWord(normalized[start..end], ids);
            start = end;
        }
    }

    private void EncodeWord(string word, List<int> ids)
    {
        var symbols = new List<int>(word.Length);
        Span<byte> bytes = stackalloc byte[4];
        foreach (var rune in word.EnumerateRunes())
        {
            if (_vocabulary.TryGetValue(rune.ToString(), out var id))
            {
                symbols.Add(id);
                continue;
            }

            var length = rune.EncodeToUtf8(bytes);
            for (var index = 0; index < length; index++)
            {
                if (_vocabulary.TryGetValue(string.Create(CultureInfo.InvariantCulture, $"<0x{bytes[index]:X2}>"), out var part))
                {
                    symbols.Add(part);
                }
                else if (_unknown >= 0 && !(_fuseUnknown && symbols.Count > 0 && symbols[^1] == _unknown))
                {
                    symbols.Add(_unknown);
                }
            }
        }

        Merge(symbols, ids);
    }

    // The pair of the lowest rank is merged first, the leftmost among equals.
    private void Merge(List<int> symbols, List<int> ids)
    {
        var count = symbols.Count;
        var value = symbols.ToArray();
        var previous = new int[count];
        var next = new int[count];
        var queue = new PriorityQueue<(int Left, int LeftId, int RightId, int Id), (int Rank, int Left)>();

        void Offer(int left)
        {
            if (left >= 0 && next[left] < count && _merges.TryGetValue(Pair(value[left], value[next[left]]), out var merge))
            {
                queue.Enqueue((left, value[left], value[next[left]], merge.Id), (merge.Rank, left));
            }
        }

        for (var index = 0; index < count; index++)
        {
            previous[index] = index - 1;
            next[index] = index + 1;
        }

        for (var index = 0; index < count; index++)
        {
            Offer(index);
        }

        while (queue.TryDequeue(out var pair, out _))
        {
            var right = next[pair.Left];
            if (value[pair.Left] != pair.LeftId || right >= count || value[right] != pair.RightId)
            {
                continue;
            }

            value[pair.Left] = pair.Id;
            value[right] = -1;
            next[pair.Left] = next[right];
            if (next[right] < count)
            {
                previous[next[right]] = pair.Left;
            }

            Offer(previous[pair.Left]);
            Offer(pair.Left);
        }

        for (var index = 0; index < count; index = next[index])
        {
            ids.Add(value[index]);
        }
    }

    private static long Pair(int left, int right) => ((long)left << 32) | (uint)right;

    private void ReadModel(JsonElement model)
    {
        if (Text(model, "type") is not (null or "BPE")
            || !(Optional(model, "byte_fallback") is { ValueKind: JsonValueKind.True })
            || !string.IsNullOrEmpty(Text(model, "continuing_subword_prefix"))
            || !string.IsNullOrEmpty(Text(model, "end_of_word_suffix")))
        {
            throw Unsupported("a model other than BPE with byte fallback");
        }

        foreach (var entry in model.GetProperty("vocab").EnumerateObject())
        {
            _vocabulary[entry.Name] = entry.Value.GetInt32();
        }

        var rank = 0;
        foreach (var merge in model.GetProperty("merges").EnumerateArray())
        {
            var parts = merge.ValueKind == JsonValueKind.Array
                ? [merge[0].GetString()!, merge[1].GetString()!]
                : merge.GetString()!.Split(' ');
            if (_vocabulary.TryGetValue(parts[0], out var left) && _vocabulary.TryGetValue(parts[1], out var right)
                && _vocabulary.TryGetValue(parts[0] + parts[1], out var id))
            {
                _merges[Pair(left, right)] = (rank, id);
            }

            rank++;
        }

        if (Text(model, "unk_token") is { } unknown && _vocabulary.TryGetValue(unknown, out var unknownId))
        {
            _unknown = unknownId;
        }

        _fuseUnknown = Optional(model, "fuse_unk") is { ValueKind: JsonValueKind.True };
    }

    private void ReadNormalizer(JsonElement? normalizer)
    {
        if (normalizer is not { } node)
        {
            return;
        }

        switch (Text(node, "type"))
        {
            case "Sequence":
                foreach (var child in node.GetProperty("normalizers").EnumerateArray())
                {
                    ReadNormalizer(child);
                }

                break;
            case "NFKC":
                _normalizers.Add(text => text.Normalize(NormalizationForm.FormKC));
                break;
            case "Replace":
                var content = node.GetProperty("content").GetString()!;
                var pattern = node.GetProperty("pattern");
                if (Text(pattern, "String") is { Length: > 0 } literal)
                {
                    _normalizers.Add(text => text.Replace(literal, content, StringComparison.Ordinal));
                }
                else
                {
                    _normalizers.Add(Replacement(Text(pattern, "Regex") ?? throw Unsupported("an empty pattern"), content));
                }

                break;
            default:
                throw Unsupported($"the normalizer {Text(node, "type")}");
        }
    }

    // .NET matches UTF-16 units, so a class that names code points above U+FFFF is read here as ranges of code points.
    private static Func<string, string> Replacement(string pattern, string content)
    {
        if (pattern is not ['[', not '^', .., ']'] || pattern.Contains('\\', StringComparison.Ordinal)
            || !pattern.Any(char.IsSurrogate))
        {
            var regex = new Regex(pattern, RegexOptions.CultureInvariant, RegexTimeout);
            var escaped = content.Replace("$", "$$", StringComparison.Ordinal);
            return text => regex.Replace(text, escaped);
        }

        var runes = pattern[1..^1].EnumerateRunes().Select(rune => rune.Value).ToArray();
        var ranges = new List<(int From, int To)>();
        for (var index = 0; index < runes.Length; index++)
        {
            if (index + 2 < runes.Length && runes[index + 1] == '-')
            {
                ranges.Add((runes[index], runes[index + 2]));
                index += 2;
            }
            else
            {
                ranges.Add((runes[index], runes[index]));
            }
        }

        return text =>
        {
            var result = new StringBuilder(text.Length);
            foreach (var rune in text.EnumerateRunes())
            {
                result.Append(ranges.Exists(range => rune.Value >= range.From && rune.Value <= range.To) ? content : rune.ToString());
            }

            return result.ToString();
        };
    }

    private void ReadPreTokenizer(JsonElement? preTokenizer)
    {
        if (preTokenizer is not { } node)
        {
            return;
        }

        if (Text(node, "type") != "Metaspace" || (Text(node, "prepend_scheme") ?? "always") != "always"
            || Optional(node, "split") is { ValueKind: JsonValueKind.False }
            || Text(node, "replacement") is not { Length: 1 } replacement)
        {
            throw Unsupported($"the pre-tokenizer {Text(node, "type")}");
        }

        _replacement = replacement[0];
    }

    private void ReadAddedTokens(JsonElement? tokens)
    {
        foreach (var token in tokens?.EnumerateArray() ?? default)
        {
            if (Optional(token, "normalized") is { ValueKind: JsonValueKind.True }
                || Optional(token, "single_word") is { ValueKind: JsonValueKind.True })
            {
                throw Unsupported("an added token that is normalized or a single word");
            }

            if (Text(token, "content") is { Length: > 0 } content)
            {
                _added.Add((content, token.GetProperty("id").GetInt32(),
                    Optional(token, "lstrip") is { ValueKind: JsonValueKind.True },
                    Optional(token, "rstrip") is { ValueKind: JsonValueKind.True }));
            }
        }
    }

    private void ReadTemplate(JsonElement? processor)
    {
        if (processor is not { } node || Text(node, "type") != "TemplateProcessing")
        {
            throw Unsupported("a post-processor other than TemplateProcessing");
        }

        var special = node.GetProperty("special_tokens");
        var target = _prefix;
        foreach (var part in node.GetProperty("single").EnumerateArray())
        {
            if (Optional(part, "Sequence") is not null)
            {
                target = _suffix;
                continue;
            }

            var name = part.GetProperty("SpecialToken").GetProperty("id").GetString()!;
            target.AddRange(special.GetProperty(name).GetProperty("ids").EnumerateArray().Select(id => id.GetInt32()));
        }
    }

    private static JsonElement? Optional(JsonElement node, string name)
        => node.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value : null;

    private static string? Text(JsonElement node, string name)
        => Optional(node, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static NotSupportedException Unsupported(string what) => new($"This tokenizer.json asks for {what}, which is not read.");
}
