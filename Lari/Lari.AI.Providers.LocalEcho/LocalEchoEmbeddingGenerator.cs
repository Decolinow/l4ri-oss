using System.Text;
using Lari.AI.Core.Providers.Ports;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.LocalEcho;

/// <summary>
/// Offline embedding generator of the <c>local-echo</c> provider. It holds no key and opens no connection: a text becomes a
/// deterministic, L2-normalised vector of hashed word counts (single words and word pairs). Texts that share words are
/// close in cosine distance, so ingestion, search and retrieval scoring can be tried without a provider. It is a lexical
/// hash, not a language model: it knows nothing about meaning or synonyms.
/// </summary>
internal sealed class LocalEchoEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    /// <summary>Vector size when neither the module setting nor the call asks for another (the RAG default).</summary>
    public const int DefaultDimensions = 1536;

    public const string DefaultModelId = "local-echo-embed-1";

    private readonly int _dimensions;

    public LocalEchoEmbeddingGenerator(int dimensions = DefaultDimensions)
    {
        _dimensions = dimensions is >= 8 and <= 8192 ? dimensions : DefaultDimensions;
    }

    public EmbeddingGeneratorMetadata Metadata => new("local-echo", null, DefaultModelId, _dimensions);

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        var dimensions = options?.Dimensions is >= 8 and <= 8192 ? options.Dimensions.Value : _dimensions;
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var value in values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(new Embedding<float>(Embed(value, dimensions)) { ModelId = options?.ModelId ?? DefaultModelId });
        }

        var tokens = values.Sum(value => ((value?.Length ?? 0) + 3) / 4);
        result.Usage = new UsageDetails { InputTokenCount = tokens, TotalTokenCount = tokens };
        return Task.FromResult(result);
    }

    /// <summary>The vector of a text: hashed counts of its words and word pairs, damped with log(1 + count) and normalised.</summary>
    internal static float[] Embed(string? text, int dimensions)
    {
        var vector = new float[dimensions];
        var words = Tokenize(text);
        for (var i = 0; i < words.Count; i++)
        {
            vector[Bucket(words[i], dimensions)] += 1f;
            if (i + 1 < words.Count)
            {
                vector[Bucket(words[i] + " " + words[i + 1], dimensions)] += 0.5f;
            }
        }

        var norm = 0d;
        for (var i = 0; i < vector.Length; i++)
        {
            if (vector[i] > 0f)
            {
                vector[i] = MathF.Log(1f + vector[i]);
                norm += vector[i] * vector[i];
            }
        }

        if (norm > 0d)
        {
            var scale = (float)(1d / Math.Sqrt(norm));
            for (var i = 0; i < vector.Length; i++)
            {
                vector[i] *= scale;
            }
        }
        else
        {
            // A text without any word still needs a valid, unit-length vector (cosine search rejects the zero vector).
            vector[0] = 1f;
        }

        return vector;
    }

    private static List<string> Tokenize(string? text)
    {
        var words = new List<string>();
        if (string.IsNullOrEmpty(text))
        {
            return words;
        }

        var current = new StringBuilder();
        foreach (var character in text)
        {
            if (char.IsLetterOrDigit(character))
            {
                current.Append(char.ToLowerInvariant(character));
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            words.Add(current.ToString());
        }

        return words;
    }

    /// <summary>FNV-1a, so the bucket of a word never changes between runs, machines or .NET versions.</summary>
    private static int Bucket(string word, int dimensions)
    {
        var hash = 2166136261u;
        foreach (var character in word)
        {
            hash = (hash ^ character) * 16777619u;
        }

        return (int)(hash % (uint)dimensions);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}

internal sealed class LocalEchoEmbeddingGeneratorFactory : IEmbeddingGeneratorFactory
{
    public string ModuleName => LocalEchoServiceExtensions.ModuleName;

    public IEmbeddingGenerator<string, Embedding<float>> CreateGenerator(string moduleName, IReadOnlyDictionary<string, string> config)
        => new LocalEchoEmbeddingGenerator(
            config.TryGetValue("EmbedDimensions", out var configured) && int.TryParse(configured, out var parsed)
                ? parsed
                : LocalEchoEmbeddingGenerator.DefaultDimensions);
}
