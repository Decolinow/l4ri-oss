using Lari.AI.ContractTests.Memory;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Qdrant.Client;
using System.Collections.Concurrent;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>Runs the shared <see cref="MemoryBackendContractTests"/> suite on the vector memory tier over a real Qdrant instance.</summary>
public sealed class QdrantVectorMemoryBackendContractTests : MemoryBackendContractTests
{
    private QdrantClient? _client;
    private CreatedCollections? _store;

    protected override async Task<IMemoryBackend?> CreateBackendAsync()
    {
        _client = await IntegrationInfrastructure.TryConnectQdrantAsync();
        if (_client is null)
        {
            return null;
        }

        _store = new CreatedCollections(new QdrantVectorStore(_client));
        var rag = new DefaultRagService(_store, new BagOfWordsEmbeddingGenerator());
        return new VectorMemoryBackend(_store, rag, BagOfWordsEmbeddingGenerator.Dimensions);
    }

    protected override async ValueTask DisposeBackendAsync()
    {
        // Only the collections this test created: the server may hold those of others.
        foreach (var name in _store?.Names.Keys ?? [])
        {
            await _store!.DeleteCollectionAsync(name, CancellationToken.None);
        }

        _client?.Dispose();
    }

    private sealed class CreatedCollections(IVectorStore inner) : IVectorStore
    {
        public ConcurrentDictionary<string, bool> Names { get; } = new(StringComparer.Ordinal);

        public Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
        {
            Names[collectionName] = true;
            return inner.CreateCollectionAsync(collectionName, dimensions, distance, cancellationToken);
        }

        public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
            => inner.DeleteCollectionAsync(collectionName, cancellationToken);

        public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
            => inner.UpsertAsync(collectionName, records, cancellationToken);

        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
            => inner.SearchAsync(collectionName, searchParams, cancellationToken);

        public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
            => inner.DeleteAsync(collectionName, id, cancellationToken);

        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
            => inner.DeleteByFilterAsync(collectionName, filter, cancellationToken);

        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
            => inner.GetPointsAsync(collectionName, ids, includeVectors, cancellationToken);

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => inner.GetCollectionInfoAsync(collectionName, cancellationToken);
    }
}
