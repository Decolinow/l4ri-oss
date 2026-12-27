using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Qdrant.Client;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Exercises <see cref="QdrantVectorStore"/> against a real Qdrant instance:
/// collection lifecycle, upsert/search/delete semantics, and payload
/// (metadata) round-tripping depend on the actual gRPC wire format and
/// scoring behavior that a mock cannot verify.
/// </summary>
public sealed class QdrantVectorStoreTests : IAsyncLifetime
{
    private QdrantClient? _client;
    private QdrantVectorStore? _store;
    private readonly List<string> _createdCollections = [];

    public async ValueTask InitializeAsync()
    {
        _client = await IntegrationInfrastructure.TryConnectQdrantAsync();
        if (_client is not null)
        {
            _store = new QdrantVectorStore(_client);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is null)
        {
            return;
        }

        foreach (var collectionName in _createdCollections)
        {
            try
            {
                await _client.DeleteCollectionAsync(collectionName);
            }
            catch
            {
                // Best-effort cleanup; a test that already deleted the
                // collection itself would otherwise fail teardown here.
            }
        }
    }

    [Fact]
    public async Task ServerVersion_IsCompatibleWithThePinnedClientProtocol()
    {
        if (_client is null)
        {
            RequireStore();
        }

        var health = await _client!.HealthAsync(TestContext.Current.CancellationToken);
        Assert.True(
            Version.TryParse(health.Version, out var serverVersion)
            && serverVersion >= new Version(1, 18),
            $"Qdrant 1.18 or newer is required by Qdrant.Client 1.18.1; server reported '{health.Version}'.");
    }

    [Fact]
    public async Task UpsertAsync_ThenSearchAsync_ReturnsTheClosestMatchFirst()
    {
        var store = RequireStore();
        var collectionName = NewCollectionName();
        await store.CreateCollectionAsync(collectionName, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken);
        // Real callers (DefaultRagService/DefaultMemoryService) always pass
        // GUID-string ids; only those round-trip losslessly through Qdrant's
        // point-id model (see ToPointId's remarks for non-GUID ids).
        var idAlpha = Guid.CreateVersion7().ToString();
        var idBeta = Guid.CreateVersion7().ToString();

        await store.UpsertAsync(
            collectionName,
            [
                new VectorRecord(idAlpha, new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), new Dictionary<string, object> { ["label"] = "alpha" }),
                new VectorRecord(idBeta, new ReadOnlyMemory<float>([0f, 1f, 0f, 0f]), new Dictionary<string, object> { ["label"] = "beta" })
            ],
            TestContext.Current.CancellationToken);

        var results = await store.SearchAsync(
            collectionName,
            new VectorSearchParams(new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), Limit: 2),
            TestContext.Current.CancellationToken);

        Assert.NotEmpty(results);
        Assert.Equal(idAlpha, results[0].Id);
        Assert.Equal("alpha", results[0].Metadata["label"]);
    }

    [Fact]
    public async Task SearchAsync_WithFilter_OnlyReturnsMatchingMetadata()
    {
        var store = RequireStore();
        var collectionName = NewCollectionName();
        await store.CreateCollectionAsync(collectionName, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken);
        var idA = Guid.CreateVersion7().ToString();
        var idB = Guid.CreateVersion7().ToString();
        await store.UpsertAsync(
            collectionName,
            [
                new VectorRecord(idA, new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), new Dictionary<string, object> { ["tenant"] = "tenant-a" }),
                new VectorRecord(idB, new ReadOnlyMemory<float>([0.9f, 0.1f, 0f, 0f]), new Dictionary<string, object> { ["tenant"] = "tenant-b" })
            ],
            TestContext.Current.CancellationToken);

        var results = await store.SearchAsync(
            collectionName,
            new VectorSearchParams(
                new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]),
                Limit: 10,
                Filter: new Dictionary<string, object> { ["tenant"] = "tenant-b" }),
            TestContext.Current.CancellationToken);

        var match = Assert.Single(results);
        Assert.Equal(idB, match.Id);
    }

    [Fact]
    public async Task DeleteByFilterAsync_RemovesEveryMatchingPointAndOnlyThose()
    {
        var store = RequireStore();
        var collectionName = NewCollectionName();
        await store.CreateCollectionAsync(collectionName, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken);
        var idA = Guid.CreateVersion7().ToString();
        var idB = Guid.CreateVersion7().ToString();
        var idC = Guid.CreateVersion7().ToString();
        await store.UpsertAsync(
            collectionName,
            [
                new VectorRecord(idA, new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), new Dictionary<string, object> { ["documentId"] = "d1" }),
                new VectorRecord(idB, new ReadOnlyMemory<float>([0.9f, 0.1f, 0f, 0f]), new Dictionary<string, object> { ["documentId"] = "d1" }),
                new VectorRecord(idC, new ReadOnlyMemory<float>([0.8f, 0.2f, 0f, 0f]), new Dictionary<string, object> { ["documentId"] = "d2" })
            ],
            TestContext.Current.CancellationToken);

        await store.DeleteByFilterAsync(
            collectionName,
            new Dictionary<string, object> { ["documentId"] = "d1" },
            TestContext.Current.CancellationToken);

        var results = await store.SearchAsync(
            collectionName,
            new VectorSearchParams(new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), Limit: 10),
            TestContext.Current.CancellationToken);
        Assert.Equal(idC, Assert.Single(results).Id);
    }

    [Fact]
    public async Task DeleteByFilterAsync_WithAnEmptyFilter_Throws()
    {
        var store = RequireStore();
        var collectionName = NewCollectionName();
        await store.CreateCollectionAsync(collectionName, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArgumentException>(
            () => store.DeleteByFilterAsync(collectionName, new Dictionary<string, object>(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteByFilterAsync_OnAnUnknownCollection_IsANoOp()
    {
        var store = RequireStore();

        var exception = await Record.ExceptionAsync(
            () => store.DeleteByFilterAsync(NewCollectionName(), new Dictionary<string, object> { ["documentId"] = "d1" }, TestContext.Current.CancellationToken));

        Assert.Null(exception);
    }

    [Fact]
    public async Task DeleteAsync_RemovesThePointFromFutureSearches()
    {
        var store = RequireStore();
        var collectionName = NewCollectionName();
        await store.CreateCollectionAsync(collectionName, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken);
        var id = Guid.CreateVersion7().ToString();
        await store.UpsertAsync(
            collectionName,
            [new VectorRecord(id, new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]))],
            TestContext.Current.CancellationToken);

        await store.DeleteAsync(collectionName, id, TestContext.Current.CancellationToken);
        var results = await store.SearchAsync(
            collectionName,
            new VectorSearchParams(new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), Limit: 10),
            TestContext.Current.CancellationToken);

        Assert.Empty(results);
    }

    [Fact]
    public async Task UpsertAsync_CalledAgainForSameId_ReplacesThePreviousVectorAndMetadata()
    {
        var store = RequireStore();
        var collectionName = NewCollectionName();
        await store.CreateCollectionAsync(collectionName, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken);
        var id = Guid.CreateVersion7().ToString();
        await store.UpsertAsync(
            collectionName,
            [new VectorRecord(id, new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), new Dictionary<string, object> { ["version"] = "1" })],
            TestContext.Current.CancellationToken);

        await store.UpsertAsync(
            collectionName,
            [new VectorRecord(id, new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), new Dictionary<string, object> { ["version"] = "2" })],
            TestContext.Current.CancellationToken);

        var results = await store.SearchAsync(
            collectionName,
            new VectorSearchParams(new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), Limit: 10),
            TestContext.Current.CancellationToken);

        var match = Assert.Single(results);
        Assert.Equal("2", match.Metadata["version"]);
    }

    [Fact]
    public async Task CreateCollectionAsync_IndexesTheDocumentIdOfThePayload_AlsoOnAnEarlierCollection()
    {
        var store = RequireStore();
        var ct = TestContext.Current.CancellationToken;
        var created = NewCollectionName();
        var earlier = NewCollectionName();
        await _client!.CreateCollectionAsync(
            earlier, new Qdrant.Client.Grpc.VectorParams { Size = 4, Distance = Qdrant.Client.Grpc.Distance.Cosine }, cancellationToken: ct);

        await store.CreateCollectionAsync(created, dimensions: 4, cancellationToken: ct);
        await store.CreateCollectionAsync(earlier, dimensions: 4, cancellationToken: ct);

        Assert.Contains("documentId", (await _client.GetCollectionInfoAsync(created, ct)).PayloadSchema.Keys);
        Assert.Contains("documentId", (await _client.GetCollectionInfoAsync(earlier, ct)).PayloadSchema.Keys);
    }

    [Fact]
    public async Task CreateCollectionAsync_CalledTwice_IsIdempotent()
    {
        var store = RequireStore();
        var collectionName = NewCollectionName();

        await store.CreateCollectionAsync(collectionName, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken);
        var exception = await Record.ExceptionAsync(
            () => store.CreateCollectionAsync(collectionName, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Null(exception);
    }

    [Fact]
    public async Task CreateCollectionAsync_WithADifferentDimension_Throws()
    {
        var store = RequireStore();
        var collectionName = NewCollectionName();
        await store.CreateCollectionAsync(collectionName, dimensions: 3, cancellationToken: TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.CreateCollectionAsync(collectionName, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("3", exception.Message);
        Assert.Contains("4", exception.Message);
    }

    [Fact]
    public async Task CreateCollectionAsync_WithADifferentDistance_Throws()
    {
        var store = RequireStore();
        var collectionName = NewCollectionName();
        await store.CreateCollectionAsync(collectionName, dimensions: 3, VectorDistance.Cosine, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.CreateCollectionAsync(collectionName, dimensions: 3, VectorDistance.Dot, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteCollectionAsync_RemovesTheCollectionEntirely()
    {
        var store = RequireStore();
        var collectionName = NewCollectionName();
        await store.CreateCollectionAsync(collectionName, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken);

        await store.DeleteCollectionAsync(collectionName, TestContext.Current.CancellationToken);

        // Recreating after deletion must succeed with no leftover state
        // (proves the collection, not just its points, was removed).
        var exception = await Record.ExceptionAsync(
            () => store.CreateCollectionAsync(collectionName, dimensions: 4, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Null(exception);
        var results = await store.SearchAsync(
            collectionName,
            new VectorSearchParams(new ReadOnlyMemory<float>([1f, 0f, 0f, 0f]), Limit: 10),
            TestContext.Current.CancellationToken);
        Assert.Empty(results);
    }

    private QdrantVectorStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip(
                $"Qdrant at {IntegrationInfrastructure.QdrantEndpointForDiagnostics} is not reachable.");
        }

        return _store;
    }

    private string NewCollectionName()
    {
        var name = $"lari_it_vectors_{Guid.NewGuid():N}";
        _createdCollections.Add(name);
        return name;
    }
}
