using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Parses, chunks, embeds, indexes, and records a batch of documents into a
/// RAG collection. Each file is processed independently and reported through
/// a per-file <see cref="ImportDocumentResult"/>.
/// </summary>
public interface IImportDocumentsService
{
    /// <summary>
    /// Imports the items into the collection of the tenant, chunked with the options, and returns one result per item.
    /// </summary>
    Task<IReadOnlyList<ImportDocumentResult>> ImportAsync(
        Guid collectionId,
        string tenantId,
        IReadOnlyList<RagImportItem> items,
        ChunkingOptions chunkingOptions,
        CancellationToken cancellationToken = default);
}
