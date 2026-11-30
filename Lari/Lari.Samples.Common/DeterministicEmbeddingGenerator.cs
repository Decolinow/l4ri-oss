using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;

namespace Lari.Samples.Common;

/// <summary>
/// Demo-only stand-in for a real embedding provider (OpenRouter/Google/
/// Bedrock) — hashes each input string into a deterministic 16-dimension
/// vector so identical/similar text always produces the same/similar
/// embedding without any external API key. Never use this for anything
/// beyond proving the distribution wiring end to end
/// (the distribution contract §2).
/// </summary>
public sealed class DeterministicEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    private const int Dimensions = 16;

    /// <summary>The generator metadata, named <c>deterministic-demo</c>.</summary>
    public EmbeddingGeneratorMetadata Metadata { get; } = new("deterministic-demo");

    /// <inheritdoc />
    public void Dispose()
    {
    }

    /// <inheritdoc />
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(Hash).ToList()));

    /// <inheritdoc />
    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(EmbeddingGeneratorMetadata) ? Metadata : null;

    private static Embedding<float> Hash(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        var vector = new float[Dimensions];
        for (var i = 0; i < Dimensions; i++)
        {
            vector[i] = hash[i % hash.Length] / 255f;
        }

        return new Embedding<float>(vector);
    }
}
