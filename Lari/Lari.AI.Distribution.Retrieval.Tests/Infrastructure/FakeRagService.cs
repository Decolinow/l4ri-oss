using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Distribution.Retrieval.Tests.Infrastructure;

/// <summary>Deterministic worker-side stand-in for a real vector-store-backed <see cref="IRagService"/>.</summary>
internal sealed class FakeRagService : IRagService
{
    public List<RagDocument> Ingested { get; } = [];
    public (string CollectionName, string Query, IDictionary<string, object>? Filter, int Limit)? LastSearch { get; private set; }
    public IReadOnlyList<RagQueryResult> ResultsToReturn { get; set; } = [];
    public Exception? ThrowOnSearch { get; set; }

    public Task IngestAsync(string collectionName, IEnumerable<RagDocument> documents, CancellationToken cancellationToken = default)
    {
        Ingested.AddRange(documents);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RagQueryResult>> SearchAsync(
        string collectionName, string query, int limit, CancellationToken cancellationToken)
        => SearchCoreAsync(collectionName, query, null, limit);

    public Task<IReadOnlyList<RagQueryResult>> SearchAsync(
        string collectionName, string query, IDictionary<string, object> filter, int limit, CancellationToken cancellationToken)
        => SearchCoreAsync(collectionName, query, filter, limit);

    private Task<IReadOnlyList<RagQueryResult>> SearchCoreAsync(
        string collectionName, string query, IDictionary<string, object>? filter, int limit)
    {
        LastSearch = (collectionName, query, filter, limit);
        if (ThrowOnSearch is not null)
        {
            throw ThrowOnSearch;
        }

        return Task.FromResult(ResultsToReturn);
    }
}
