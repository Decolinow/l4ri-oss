using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// A graph document store that stores nothing and finds nothing, for hosts without a knowledge graph.
/// </summary>
public sealed class NullGraphDocumentStore : IGraphDocumentStore
{
    /// <summary>Always <c>null</c>.</summary>
    public ModuleCategory? RequiredCategory => null;

    /// <summary>Does nothing.</summary>
    public Task IndexDocumentAsync(GraphDocument document, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>Does nothing.</summary>
    public Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>Always returns an empty list.</summary>
    public Task<IReadOnlyList<GraphChunk>> SearchAsync(
        string tenantId,
        string query,
        int limit = 10,
        Guid? collectionId = null,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<GraphChunk>>([]);

    /// <inheritdoc />
    public Task<IReadOnlyList<GraphEntity>> GetChunkEntitiesAsync(
        string tenantId,
        string chunkId,
        CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<GraphEntity>>([]);
}
