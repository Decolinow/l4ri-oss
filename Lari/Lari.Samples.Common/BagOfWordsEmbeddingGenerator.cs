using System.Globalization;
using System.Text;
using Microsoft.Extensions.AI;

namespace Lari.Samples.Common;

/// <summary>
/// A demo-only embedding generator that gives retrieval examples a usable ranking without a provider: each word
/// (lower case, accents removed, a crude stem, very short words and a few common function words ignored) is hashed into one of <see cref="Dimensions"/> buckets with a plus or minus sign, and the vector is
/// normalised. Texts that share words are therefore close and unrelated texts are nearly orthogonal, which the
/// 16-dimension <see cref="DeterministicEmbeddingGenerator"/> (a hash of the whole text) cannot offer.
/// </summary>
/// <remarks>
/// It has no notion of meaning: "refund" and "money back" share nothing, so the vectors say nothing about them. That
/// is the honest limit of every offline example that uses it; a real embedding model is what real mode brings. The
/// output is fully deterministic and needs no network.
/// </remarks>
public sealed class BagOfWordsEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    /// <summary>Length of every vector.</summary>
    public const int Dimensions = 64;

    private static readonly HashSet<string> Ignored = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "you", "your", "how", "can", "are", "was", "this", "that", "from", "into",
        "what", "when", "does", "not", "all", "any", "has", "have", "will", "its", "but", "per", "out", "use",
        "uma", "para", "com", "que", "dos", "das", "por", "mas", "nao"
    };

    /// <summary>The generator metadata, named <c>bag-of-words-demo</c>.</summary>
    public EmbeddingGeneratorMetadata Metadata { get; } = new("bag-of-words-demo");

    /// <inheritdoc />
    public void Dispose()
    {
    }

    /// <inheritdoc />
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(Embed).ToList()));

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(EmbeddingGeneratorMetadata) ? Metadata : null;

    /// <summary>The words an embedding counts for <paramref name="text"/>, in order (exposed so a test can pin the tokenizer).</summary>
    public static IReadOnlyList<string> Words(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var words = new List<string>();
        var builder = new StringBuilder();
        foreach (var character in text.Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(character))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
            else
            {
                Flush(builder, words);
            }
        }

        Flush(builder, words);
        return words;
    }

    private static void Flush(StringBuilder builder, List<string> words)
    {
        if (builder.Length == 0)
        {
            return;
        }

        var word = builder.ToString();
        builder.Clear();
        // A deliberately crude stemmer: plural "s", then "ing" or "ed", so export, exports, exported and exporting agree.
        if (word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal))
        {
            word = word[..^1];
        }

        if (word.Length > 5 && word.EndsWith("ing", StringComparison.Ordinal))
        {
            word = word[..^3];
        }
        else if (word.Length > 4 && word.EndsWith("ed", StringComparison.Ordinal))
        {
            word = word[..^2];
        }

        if (word.Length >= 3 && !Ignored.Contains(word))
        {
            words.Add(word);
        }
    }

    private static Embedding<float> Embed(string text)
    {
        var vector = new float[Dimensions];
        foreach (var word in Words(text))
        {
            // FNV-1a over the UTF-16 code units: stable across runs and platforms.
            uint hash = 2166136261;
            foreach (var character in word)
            {
                hash = (hash ^ character) * 16777619;
            }

            var bucket = (int)((hash >> 4) % Dimensions);
            vector[bucket] += ((hash >> 16) & 1) == 0 ? 1f : -1f;
        }

        Normalize(vector);

        // A very small component derived from the whole text. Two chunks that share no word with a query would otherwise
        // tie at exactly zero and the store would order them by random chunk id; this makes the order depend on the text,
        // so two runs rank the same. It is a hash, not meaning.
        var noise = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text));
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] += ((noise[i % noise.Length] / 255f) - 0.5f) * 0.002f;
        }

        Normalize(vector);
        return new Embedding<float>(vector);
    }

    private static void Normalize(float[] vector)
    {
        var norm = MathF.Sqrt(vector.Sum(value => value * value));
        if (norm == 0)
        {
            return;
        }

        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] /= norm;
        }
    }
}
