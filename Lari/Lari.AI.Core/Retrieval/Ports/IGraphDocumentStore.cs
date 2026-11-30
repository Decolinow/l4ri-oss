using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>Stores documents in a knowledge graph and searches them.</summary>
public interface IGraphDocumentStore
{
    /// <summary>The module category the store belongs to; <c>null</c> when it has none.</summary>
    ModuleCategory? RequiredCategory { get; }

    /// <summary>Writes the document, its chunks and entities.</summary>
    Task IndexDocumentAsync(GraphDocument document, CancellationToken cancellationToken = default);

    /// <summary>Removes the document and its chunks.</summary>
    Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches the tenant's chunks for <paramref name="query"/>, optionally within one collection.
    /// </summary>
    Task<IReadOnlyList<GraphChunk>> SearchAsync(
        string tenantId,
        string query,
        int limit = 10,
        Guid? collectionId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the entities associated with a specific chunk.
    /// Returns an empty list if the chunk is not found or has no entities.
    /// </summary>
    Task<IReadOnlyList<GraphEntity>> GetChunkEntitiesAsync(
        string tenantId,
        string chunkId,
        CancellationToken cancellationToken = default);
}
