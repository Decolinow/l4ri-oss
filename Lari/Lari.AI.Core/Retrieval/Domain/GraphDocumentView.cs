using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>The graph of one document: the entity count of each chunk and the entities mentioned most.</summary>
/// <param name="DocumentId">The document.</param>
/// <param name="CollectionId">The collection the document was indexed into; null when none was recorded.</param>
/// <param name="ChunkEntityCounts">Every chunk of the document in the graph (at most <see cref="MaxChunks"/>), ordered by chunk index.</param>
/// <param name="TopEntities">
/// Entities of the document, most mentioned first; <see cref="GraphEntitySummary.Mentions"/> counts the chunks of this document
/// that mention the entity.
/// </param>
public sealed record GraphDocumentView(
    Guid DocumentId,
    Guid? CollectionId,
    IReadOnlyList<GraphChunkEntityCount> ChunkEntityCounts,
    IReadOnlyList<GraphEntitySummary> TopEntities)
{
    /// <summary>The most chunks a store lists for one document.</summary>
    public const int MaxChunks = 10_000;
}

/// <summary>The number of distinct entities one chunk mentions.</summary>
public sealed record GraphChunkEntityCount(int ChunkIndex, int EntityCount);
