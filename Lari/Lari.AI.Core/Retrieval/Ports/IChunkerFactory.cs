using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Retrieval.Domain;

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
}
