using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>One chunk in the graph with the entities it mentions and the chunks that share entities with it.</summary>
/// <param name="ChunkId">The graph chunk id (<c>{documentId}-{chunkIndex}</c>).</param>
/// <param name="ChunkIndex">Index of the chunk in its document.</param>
/// <param name="DocumentId">The document the chunk belongs to; null when the graph holds no document link.</param>
/// <param name="Content">The chunk text as stored in the graph.</param>
/// <param name="Entities">Entities the chunk mentions (at most <see cref="MaxEntities"/>); mentions are counted across the tenant.</param>
/// <param name="Related">Chunks that mention at least one of the same entities, most shared first, at most the requested limit.</param>
public sealed record GraphChunkView(
    string ChunkId,
    int ChunkIndex,
    Guid? DocumentId,
    string Content,
    IReadOnlyList<GraphEntitySummary> Entities,
    IReadOnlyList<GraphRelatedChunk> Related)
{
    /// <summary>The most entities a store lists for one chunk.</summary>
    public const int MaxEntities = 100;
}

/// <summary>A chunk related to another one through shared entities.</summary>
public sealed record GraphRelatedChunk(string ChunkId, int ChunkIndex, Guid? DocumentId, string Excerpt, int SharedEntities);
