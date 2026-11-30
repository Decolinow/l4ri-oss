using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Providers.Ports;

/// <summary>
/// Factory that builds an <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/>
/// for a specific provider module using per-tenant configuration values.
/// Mirrors <see cref="IChatClientFactory"/> for model providers.
/// </summary>
public interface IEmbeddingGeneratorFactory
{
    /// <summary>Module name this factory supports (e.g. "openrouter").</summary>
    string ModuleName { get; }

    /// <summary>
    /// Creates an embedding generator for the given module using the supplied
    /// configuration key/value pairs.
    /// </summary>
    IEmbeddingGenerator<string, Embedding<float>> CreateGenerator(
        string moduleName,
        IReadOnlyDictionary<string, string> config);
}
