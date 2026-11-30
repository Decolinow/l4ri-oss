namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// The graph of one RAG collection: counts over the whole collection and one page of its documents. Entities are counted once per
/// normalized name; a relationship is one chunk-mentions-entity link.
/// </summary>
/// <param name="Entities">Distinct entities mentioned by the collection's chunks.</param>
/// <param name="Relationships">Chunk-to-entity mention links of the collection.</param>
/// <param name="Documents">Documents of the collection in the graph (not only the page).</param>
/// <param name="Chunks">Chunks of the collection in the graph.</param>
/// <param name="DocumentPage">The requested page of documents, ordered by document id (ordinal).</param>
public sealed record GraphCollectionView(
    int Entities,
    int Relationships,
    int Documents,
    int Chunks,
    IReadOnlyList<GraphCollectionDocument> DocumentPage);

/// <summary>One document of a collection with its chunk count and the number of distinct entities its chunks mention.</summary>
public sealed record GraphCollectionDocument(Guid DocumentId, int ChunkCount, int EntityCount);
