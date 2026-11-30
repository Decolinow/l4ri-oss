using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Wraps the vector store a RAG collection is written to and searched in, and refuses a vector whose length is not the collection's
/// <see cref="RagCollectionRecord.EmbeddingDimensions"/> with an <see cref="EmbeddingDimensionMismatchException"/> that names the embedding
/// model and the collection. Without it each store reports the mismatch in its own words (a Qdrant gRPC error, a late failure) and
/// the operator cannot tell which of the model or the collection to change. Only the collection it was built for is checked; every
/// other call passes through.
/// </summary>
internal sealed class CollectionDimensionCheckedVectorStore(
    IVectorStore inner,
    string collectionName,
    string collectionLabel,
    int expectedDimensions,
    Func<string> embeddingModel) : IVectorStore
{
    public Task UpsertAsync(string name, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
    {
        if (!IsChecked(name))
        {
            return inner.UpsertAsync(name, records, cancellationToken);
        }

        var materialized = records.ToList();
        foreach (var record in materialized)
        {
            Verify(record.Vector.Length);
        }

        return inner.UpsertAsync(name, materialized, cancellationToken);
    }

    public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string name, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
    {
        if (IsChecked(name))
        {
            Verify(searchParams.Vector.Length);
        }

        return inner.SearchAsync(name, searchParams, cancellationToken);
    }

    public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string name, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
        => inner.GetPointsAsync(name, ids, includeVectors, cancellationToken);

    public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string name, CancellationToken cancellationToken = default)
        => inner.GetCollectionInfoAsync(name, cancellationToken);

    public Task DeleteAsync(string name, string id, CancellationToken cancellationToken = default)
        => inner.DeleteAsync(name, id, cancellationToken);

    public Task DeleteByFilterAsync(string name, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
        => inner.DeleteByFilterAsync(name, filter, cancellationToken);

    public Task CreateCollectionAsync(string name, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
        => inner.CreateCollectionAsync(name, dimensions, distance, cancellationToken);

    public Task DeleteCollectionAsync(string name, CancellationToken cancellationToken = default)
        => inner.DeleteCollectionAsync(name, cancellationToken);

    private bool IsChecked(string name) => string.Equals(name, collectionName, StringComparison.Ordinal);

    private void Verify(int actualDimensions)
    {
        if (actualDimensions != expectedDimensions)
        {
            throw new EmbeddingDimensionMismatchException(expectedDimensions, actualDimensions, embeddingModel(), collectionLabel);
        }
    }
}
