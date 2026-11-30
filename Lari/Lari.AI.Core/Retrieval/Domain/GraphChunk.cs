namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// A chunk of a document as stored in the knowledge graph.
/// </summary>
/// <param name="Id">Chunk identifier.</param>
/// <param name="ChunkIndex">Position of the chunk in the document.</param>
/// <param name="Content">Chunk text.</param>
/// <param name="SectionPath">Heading path of the section the chunk belongs to; <c>null</c> when it has none.</param>
/// <param name="BlockType">Kind of block the chunk came from; <c>null</c> when unknown.</param>
/// <param name="Entities">Entities extracted from the chunk; <c>null</c> when none were extracted.</param>
/// <param name="DocumentId">Identifier of the document, filled in by searches that return chunks across documents.</param>
/// <param name="DocumentTitle">Title of the document, filled in by searches that return chunks across documents.</param>
public sealed record GraphChunk(
    string Id,
    int ChunkIndex,
    string Content,
    string? SectionPath,
    string? BlockType,
    IReadOnlyList<GraphEntity>? Entities = null,
    string? DocumentId = null,
    string? DocumentTitle = null);
