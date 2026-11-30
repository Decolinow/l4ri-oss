using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>Stores embedding vectors and searches them.</summary>
public interface IVectorStore
{
    /// <summary>Inserts or replaces the records of the collection.</summary>
    Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default);
    /// <summary>Returns the records of the collection nearest to the query vector, best first.</summary>
    Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default);
    /// <summary>Removes the record with the given id from the collection.</summary>
    Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every point whose payload matches all conditions of <paramref name="filter"/> (AND). An empty filter throws
    /// <see cref="ArgumentException"/> because it would empty the collection; an unknown collection is a no-op.
    /// </summary>
    Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads points by id in one call. An id the store does not hold is absent from the result (so is every id of an unknown
    /// collection, which is not an error); the order of the result is not specified. The vector is returned only when
    /// <paramref name="includeVectors"/> is true.
    /// </summary>
    Task<IReadOnlyList<VectorPoint>> GetPointsAsync(
        string collectionName,
        IReadOnlyList<string> ids,
        bool includeVectors,
        CancellationToken cancellationToken = default);

    /// <summary>What the store reports about a collection; null for an unknown collection.</summary>
    Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates the collection with vectors of <paramref name="dimensions"/> dimensions, compared with <paramref name="distance"/>.
    /// </summary>
    Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default);
    /// <summary>Deletes the collection with all its records.</summary>
    Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default);
}
