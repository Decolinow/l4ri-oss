using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>Searches a knowledge graph for chunks relevant to a query.</summary>
public interface IGraphRetrievalBackend
{
    /// <summary>
    /// Returns up to <paramref name="limit"/> ranked results for the tenant, optionally within one collection.
    /// </summary>
    Task<IReadOnlyList<RankedResult>> SearchAsync(
        string tenantId,
        string query,
        int limit,
        Guid? collectionId = null,
        CancellationToken cancellationToken = default);
}
