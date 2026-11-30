namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// A document to index in the knowledge graph, with its chunks.
/// </summary>
/// <param name="Id">Document identifier.</param>
/// <param name="TenantId">Owning tenant.</param>
/// <param name="Title">Document title.</param>
/// <param name="FileName">Original file name.</param>
/// <param name="Chunks">The chunks of the document.</param>
public sealed record GraphDocument(
    Guid Id,
    string TenantId,
    string Title,
    string FileName,
    IReadOnlyList<GraphChunk> Chunks)
{
    /// <summary>
    /// The RAG collection the document belongs to. Null for a document indexed before collections were recorded; such
    /// a document is not returned by a search restricted to a collection.
    /// </summary>
    public Guid? CollectionId { get; init; }
}
