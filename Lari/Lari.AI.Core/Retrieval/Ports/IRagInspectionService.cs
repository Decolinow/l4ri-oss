using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Read-only inspection of what a RAG collection holds: the catalog (documents and their vector chunk ids), the vector store (chunk
/// text, location and the embedding record) and, when the tenant has a graph store that can explore, the graph (entities, mentions,
/// related chunks). Every call is scoped to the tenant: a collection, a document or a chunk of another tenant is reported as
/// missing (null). Without a graph store the views are still answered, with <c>GraphAvailable</c> false and no graph content.
/// </summary>
public interface IRagInspectionService
{
    /// <summary>The summary and one page of the documents of a collection; null for an unknown collection.</summary>
    Task<RagCollectionGraphView?> GetCollectionGraphAsync(
        string tenantId, Guid collectionId, int offset, int limit, CancellationToken cancellationToken = default);

    /// <summary>One document with a page of its chunks and its top entities; null for an unknown document.</summary>
    Task<RagDocumentGraphView?> GetDocumentGraphAsync(
        string tenantId, Guid documentId, int chunkOffset, int chunkLimit, int entityLimit, CancellationToken cancellationToken = default);

    /// <summary>One chunk of a document; null for an unknown document and for an index outside the document's chunks.</summary>
    Task<RagChunkView?> GetChunkAsync(
        string tenantId, Guid documentId, int chunkIndex, int neighborLimit, bool includeVector, CancellationToken cancellationToken = default);

    /// <summary>
    /// Maps the documents and chunk indices of graph entity sources to the catalog: for each source whose document the tenant owns, the
    /// collection and the vector point id of the chunk. A source whose document is unknown (or not a catalog document) has no entry.
    /// </summary>
    Task<IReadOnlyDictionary<(string DocumentId, int ChunkIndex), RagSourceLink>> ResolveSourcesAsync(
        string tenantId, IReadOnlyList<GraphEntitySource> sources, CancellationToken cancellationToken = default);
}
