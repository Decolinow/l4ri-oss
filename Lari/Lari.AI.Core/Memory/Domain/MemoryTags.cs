namespace Lari.AI.Core.Memory.Domain;

/// <summary>The rules of the optional tags of a memory.</summary>
public static class MemoryTags
{
    /// <summary>Most tags one memory can have.</summary>
    public const int MaximumCount = 8;
    /// <summary>Shortest tag, in characters, after folding.</summary>
    public const int MinimumLength = 2;
    /// <summary>Longest tag, in characters, after folding.</summary>
    public const int MaximumLength = 32;

    /// <summary>
    /// Folds each tag to lower case with dashes between words, removes duplicates and keeps the order. Throws
    /// <see cref="ArgumentException"/> when there are more than <see cref="MaximumCount"/> tags, or a tag is shorter than
    /// <see cref="MinimumLength"/> or longer than <see cref="MaximumLength"/> after folding, or has a control character.
    /// Returns <see langword="null"/> when there are none.
    /// </summary>
    public static IReadOnlyList<string>? Normalize(IReadOnlyList<string>? tags)
    {
        if (tags is null)
        {
            return null;
        }

        var result = new List<string>(tags.Count);
        foreach (var raw in tags)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var tag = MemoryMapQueryEvaluator.NormaliseTag(raw);
            if (tag.Length < MinimumLength || tag.Length > MaximumLength || tag.Any(char.IsControl))
            {
                throw new ArgumentException(
                    $"A tag must have between {MinimumLength} and {MaximumLength} characters and no control characters.", nameof(tags));
            }

            if (!result.Contains(tag, StringComparer.Ordinal))
            {
                result.Add(tag);
            }
        }

        if (result.Count > MaximumCount)
        {
            throw new ArgumentException($"A memory can have at most {MaximumCount} tags.", nameof(tags));
        }

        return result.Count == 0 ? null : result;
    }
}
