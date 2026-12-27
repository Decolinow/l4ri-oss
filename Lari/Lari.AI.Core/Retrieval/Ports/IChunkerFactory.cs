using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Creates an <see cref="ITextChunker"/> for the requested
/// <see cref="ChunkingOptions"/>. Implementations decide which chunker
/// supports each <see cref="ChunkingStrategyKind"/>.
/// </summary>
public interface IChunkerFactory
{
    /// <summary>Creates the chunker for <paramref name="options"/>. <paramref name="tenantId"/> is used only by chunkers that call an embedding model, to attribute the usage.</summary>
    ITextChunker Create(ChunkingOptions options, string? tenantId = null);

    /// <summary>
    /// As <see cref="Create(ChunkingOptions, string?)"/>, for a chunker whose embedding calls must use the embedder of the collection being
    /// ingested: <paramref name="embeddingGenerator"/> (null: the factory's own) and the module name its usage is recorded under. A
    /// factory that does not override this ignores both.
    /// </summary>
    ITextChunker Create(
        ChunkingOptions options,
        string? tenantId,
        IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator,
        string? embeddingModuleName)
        => Create(options, tenantId);
}
