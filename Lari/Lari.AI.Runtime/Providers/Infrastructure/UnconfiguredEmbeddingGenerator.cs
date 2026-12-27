using Microsoft.Extensions.AI;

namespace Lari.AI.Runtime.Providers.Infrastructure;

/// <summary>
/// Host-default embedding generator that fails with a clear, actionable error
/// when no embedding provider is explicitly configured. Replaces the previous
/// "last registration wins" behavior, where whichever provider registered last
/// silently became the host default. A host should
/// register an explicit default (e.g. OpenRouter when an API key is present)
/// instead of this stub.
/// </summary>
public sealed class UnconfiguredEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    /// <summary>Metadata of the generator: provider <c>unconfigured</c>.</summary>
    public EmbeddingGeneratorMetadata Metadata => new(
        providerName: "unconfigured",
        defaultModelId: "n/a");

    /// <summary>
    /// Always throws <see cref="InvalidOperationException"/>: no embedding provider is configured.
    /// </summary>
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values,
        EmbeddingGenerationOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        throw new InvalidOperationException(
            "No embedding generator is configured. Set Modules:openrouter:ApiKey to use the " +
            "default OpenRouter embedding provider, or enable a specific embedding module " +
            "(google-gemini/google/amazon/zai/pollinations) and select it on the RAG collection.");
    }

    /// <inheritdoc />
    public void Dispose() { }

    /// <summary>
    /// Returns the generator itself when <paramref name="serviceType"/> fits, otherwise <c>null</c>.
    /// </summary>
    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType.IsInstanceOfType(this) ? this : null;
}
