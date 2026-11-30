using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.ContractTests;

/// <summary>
/// Shared fake <see cref="IVectorStore"/> for <see cref="RagServiceContractTests"/>:
/// mutable so each <c>[Fact]</c> seeds the exact results it wants, and both
/// the local and remote subclasses read from the same instance.
/// </summary>
public sealed class SeedableVectorStore : IVectorStore
{
    public List<VectorSearchResult> Results { get; } = [];
    public List<(string CollectionName, List<VectorRecord> Records)> Upserts { get; } = [];
    public VectorSearchParams? LastSearchParams { get; private set; }

    public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
    {
        Upserts.Add((collectionName, records.ToList()));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(
        string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
    {
        LastSearchParams = searchParams;
        return Task.FromResult<IReadOnlyList<VectorSearchResult>>(Results);
    }

    public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(
        string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
    {
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<VectorPoint> points = Upserts
            .Where(upsert => upsert.CollectionName == collectionName)
            .SelectMany(upsert => upsert.Records)
            .Where(record => wanted.Contains(record.Id))
            .Select(record => new VectorPoint(
                record.Id, new Dictionary<string, object>(record.Metadata ?? new Dictionary<string, object>()), includeVectors ? record.Vector : null))
            .ToList();
        return Task.FromResult(points);
    }

    public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
        => Task.FromResult<VectorCollectionInfo?>(null);

    public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task CreateCollectionAsync(
        string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}
