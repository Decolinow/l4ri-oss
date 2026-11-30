using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Vector;

namespace Lari.AI.Runtime.Memory.Application;

/// <summary>
/// Wraps the vector store that memory writes to and reads from, and refuses a vector whose length is not the configured
/// embedding length with <see cref="EmbeddingDimensionMismatchException"/>. Every store reports a wrong length in its own way
/// (an opaque provider error, or a late failure); the check runs before the store is called, so the error is the same for all of them.
/// Collection creation and deletes pass through unchanged.
/// </summary>
internal sealed class DimensionCheckedVectorStore(IVectorStore inner, int expectedDimensions) : IVectorStore
{
    public async Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
    {
        var checkedRecords = records.ToList();
        foreach (var record in checkedRecords)
        {
            Verify(record.Vector.Length);
        }

        try
        {
            await inner.UpsertAsync(collectionName, checkedRecords, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The store failed after the embedding was made: the caller can tell it from a provider error and queue the write.
            throw new MemoryVectorStoreWriteException(ex);
        }
    }

    public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
    {
        Verify(searchParams.Vector.Length);
        return inner.SearchAsync(collectionName, searchParams, cancellationToken);
    }

    public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
        => inner.GetPointsAsync(collectionName, ids, includeVectors, cancellationToken);

    public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
        => inner.GetCollectionInfoAsync(collectionName, cancellationToken);

    public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
        => inner.DeleteAsync(collectionName, id, cancellationToken);

    public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
        => inner.DeleteByFilterAsync(collectionName, filter, cancellationToken);

    public Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
        => inner.CreateCollectionAsync(collectionName, dimensions, distance, cancellationToken);

    public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
        => inner.DeleteCollectionAsync(collectionName, cancellationToken);

    private void Verify(int actualDimensions)
    {
        if (actualDimensions != expectedDimensions)
        {
            throw new EmbeddingDimensionMismatchException(expectedDimensions, actualDimensions);
        }
    }
}
