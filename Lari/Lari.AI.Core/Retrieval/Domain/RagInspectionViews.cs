using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>The collection of the inspection views with the embedding setup it was indexed with.</summary>
public sealed record RagInspectedCollection(
    Guid Id,
    string Name,
    string VectorStoreName,
    int EmbeddingDimensions,
    string? EmbeddingModuleName,
    string? EmbeddingModel);

/// <summary>Counts of the collection's graph; absent from <see cref="RagCollectionGraphView"/> when no graph store answers.</summary>
public sealed record RagGraphSummary(int Documents, int Chunks, int Entities, int Relationships);

/// <summary>One document of the collection in the list of the Graph tab: the catalog record joined with the graph counts.</summary>
public sealed record RagInspectedDocument(
    Guid Id,
    string Title,
    RagDocumentStatus Status,
    int ChunkCount,
    int EntityCount,
    bool GraphIndexed);

/// <summary>A page of items with the total count.</summary>
public sealed record RagInspectionPage<T>(int Total, int Offset, int Limit, IReadOnlyList<T> Items);

/// <summary>
/// The Graph tab's collection view: the catalog and the graph side by side. <see cref="Summary"/> is null and
/// <see cref="GraphAvailable"/> false when the tenant has no graph store that can explore.
/// </summary>
public sealed record RagCollectionGraphView(
    RagInspectedCollection Collection,
    bool GraphAvailable,
    bool ExtractionEnabled,
    RagGraphSummary? Summary,
    RagInspectionPage<RagInspectedDocument> Documents);

/// <summary>The document as the document graph view reports it. <see cref="Indexed"/> is false when the record has no vector chunk ids.</summary>
public sealed record RagInspectedDocumentHeader(
    Guid Id,
    string Title,
    Guid CollectionId,
    RagDocumentStatus Status,
    bool Indexed,
    int ChunkCount);

/// <summary>One chunk of the list: from the catalog id and the vector payload; the entity count comes from the graph.</summary>
public sealed record RagChunkListItem(
    int Index,
    string GraphChunkId,
    string VectorPointId,
    bool Found,
    string? SectionPath,
    string Excerpt,
    int EntityCount);

/// <summary>The graph of one document with its chunks (paged) and the entities mentioned most.</summary>
public sealed record RagDocumentGraphView(
    RagInspectedDocumentHeader Document,
    bool GraphAvailable,
    bool GraphIndexed,
    RagInspectionPage<RagChunkListItem> Chunks,
    IReadOnlyList<GraphEntitySummary> Entities);

/// <summary>What the vector store holds for a chunk; <see cref="Vector"/> only on request and at most <see cref="MaxVectorDimensions"/> numbers.</summary>
public sealed record RagEmbeddingRecord(
    string VectorStoreName,
    string PointId,
    int Dimensions,
    string Distance,
    string? EmbeddingModuleName,
    string? EmbeddingModel,
    IReadOnlyList<string> PayloadKeys,
    bool Found,
    IReadOnlyList<float>? Vector)
{
    /// <summary>The raw vector is returned only for collections up to this many dimensions.</summary>
    public const int MaxVectorDimensions = 4096;
}

/// <summary>The previous or next chunk of a chunk.</summary>
public sealed record RagChunkNeighbor(int Index, string Excerpt);

/// <summary>A chunk that shares entities with the inspected one.</summary>
public sealed record RagRelatedChunk(int Index, Guid? DocumentId, string Excerpt, int SharedEntities);

/// <summary>One chunk with its text, its embedding record, the entities it mentions and its neighbours.</summary>
public sealed record RagChunkView(
    int Index,
    bool GraphAvailable,
    string Text,
    string? SectionPath,
    int? PageStart,
    int? PageEnd,
    int? CharStart,
    int? CharEnd,
    RagEmbeddingRecord Embedding,
    IReadOnlyList<GraphEntitySummary> Entities,
    RagChunkNeighbor? Previous,
    RagChunkNeighbor? Next,
    IReadOnlyList<RagRelatedChunk> Related);

/// <summary>Where a graph entity source lives in the RAG catalog, so the explorer can link to the RAG tab.</summary>
public sealed record RagSourceLink(Guid DocumentId, Guid CollectionId, string? VectorPointId);
