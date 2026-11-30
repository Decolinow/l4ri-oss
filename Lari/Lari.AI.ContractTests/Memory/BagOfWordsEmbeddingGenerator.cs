using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace Lari.AI.ContractTests.Memory;

/// <summary>
/// Deterministic embedding generator for contract tests: every word is hashed into one of <see cref="Dimensions"/>
/// buckets, so texts that share words have a positive cosine similarity and texts that share none are orthogonal.
/// Text without a word embeds to the zero vector.
/// </summary>
public sealed partial class BagOfWordsEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int Dimensions = 64;

    public EmbeddingGeneratorMetadata Metadata => new("bag-of-words");

    public void Dispose()
    {
    }

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
            values.Select(value => new Embedding<float>(Embed(value))).ToList()));

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(EmbeddingGeneratorMetadata) ? Metadata : null;

    private static float[] Embed(string text)
    {
        var vector = new float[Dimensions];
        foreach (Match word in Word().Matches(text.ToLowerInvariant()))
        {
            var hash = 17;
            foreach (var character in word.Value)
            {
                hash = unchecked((hash * 31) + character);
            }

            vector[(hash & int.MaxValue) % Dimensions] += 1f;
        }

        return vector;
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();
}
