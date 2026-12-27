using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Xunit;

namespace Lari.AI.ContractTests.Retrieval;

/// <summary>
/// Behavioral contract every <see cref="IVectorStore"/> must satisfy: cosine scores in [0, 1] for non-negative vectors,
/// limit and minimum score, replace-by-id, dimension checks, typed metadata filters (strings, integers, booleans) and
/// delete by filter. The id a search returns is the id that was upserted, whatever its shape.
/// </summary>
public abstract class VectorStoreContractTests : IAsyncLifetime
{
    private readonly List<string> _collections = [];
    private IVectorStore? _store;

    protected abstract Task<IVectorStore?> CreateStoreAsync();

    protected virtual ValueTask DisposeStoreAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => _store = await CreateStoreAsync();

    public async ValueTask DisposeAsync()
    {
        if (_store is not null)
        {
            foreach (var collection in _collections)
            {
                try
                {
                    await _store.DeleteCollectionAsync(collection);
                }
                catch
                {
                    // Best-effort cleanup; a test may already have deleted its collection.
                }
            }
        }

        await DisposeStoreAsync();
    }

    [Fact]
    public async Task Search_ReturnsTheClosestFirst()
    {
        var (store, collection) = await NewCollectionAsync();
        var far = NewId();
        var near = NewId();
        await store.UpsertAsync(collection, [Record(far, [0f, 1f, 0f, 0f]), Record(near, [1f, 0.1f, 0f, 0f])], Ct);

        var results = await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 5), Ct);

        Assert.Equal(near, results[0].Id);
        Assert.True(results[0].Score > results[^1].Score);
    }

    [Fact]
    public async Task Search_ScoresAreCosineInZeroToOne_ForNonNegativeVectors()
    {
        var (store, collection) = await NewCollectionAsync();
        await store.UpsertAsync(
            collection,
            [Record(NewId(), [1f, 0f, 0f, 0f]), Record(NewId(), [1f, 1f, 0f, 0f]), Record(NewId(), [0f, 1f, 0f, 0f])],
            Ct);

        var results = await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 5), Ct);

        Assert.Equal(3, results.Count);
        Assert.All(results, r => Assert.InRange(r.Score, 0.0, 1.0 + 1e-6));
        Assert.Equal(1.0, results[0].Score, 4);
        Assert.Equal(Math.Sqrt(0.5), results[1].Score, 4);
        Assert.Equal(0.0, results[2].Score, 4);
    }

    [Fact]
    public async Task Search_LimitIsRespected()
    {
        var (store, collection) = await NewCollectionAsync();
        await store.UpsertAsync(collection, Enumerable.Range(0, 5).Select(i => Record(NewId(), [1f, i * 0.1f, 0f, 0f])), Ct);

        var results = await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 2), Ct);

        Assert.Equal(2, results.Count);
    }

    [Fact]
    public async Task Search_LimitLargerThanTheCollection_ReturnsAll()
    {
        var (store, collection) = await NewCollectionAsync();
        await store.UpsertAsync(collection, [Record(NewId(), [1f, 0f, 0f, 0f]), Record(NewId(), [1f, 1f, 0f, 0f])], Ct);

        var results = await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 100), Ct);

        Assert.Equal(2, results.Count);
    }

    [Fact]
    public async Task Search_MinScore_DropsLowerResults()
    {
        var (store, collection) = await NewCollectionAsync();
        var close = NewId();
        await store.UpsertAsync(collection, [Record(close, [1f, 0.05f, 0f, 0f]), Record(NewId(), [0f, 1f, 0f, 0f])], Ct);

        var results = await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 5, MinScore: 0.5), Ct);

        Assert.Equal([close], results.Select(r => r.Id));
    }

    [Fact]
    public async Task Search_UnknownCollection_ReturnsEmpty()
    {
        var store = RequireStore();

        var results = await store.SearchAsync(NewName(), new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 5), Ct);

        Assert.Empty(results);
    }

    [Fact]
    public async Task Search_WithAnotherDimension_Throws()
    {
        var (store, collection) = await NewCollectionAsync();
        await store.UpsertAsync(collection, [Record(NewId(), [1f, 0f, 0f, 0f])], Ct);

        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f), Limit: 5), Ct));
    }

    [Fact]
    public async Task Upsert_WithAnotherDimension_Throws()
    {
        var (store, collection) = await NewCollectionAsync();

        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await store.UpsertAsync(collection, [Record(NewId(), [1f, 0f])], Ct));
    }

    [Fact]
    public async Task Upsert_SameId_Replaces()
    {
        var (store, collection) = await NewCollectionAsync();
        var id = NewId();
        await store.UpsertAsync(collection, [Record(id, [1f, 0f, 0f, 0f], new() { ["label"] = "old" })], Ct);
        await store.UpsertAsync(collection, [Record(id, [0f, 1f, 0f, 0f], new() { ["label"] = "new" })], Ct);

        var results = await store.SearchAsync(collection, new VectorSearchParams(V(0f, 1f, 0f, 0f), Limit: 5), Ct);

        var hit = Assert.Single(results);
        Assert.Equal(id, hit.Id);
        Assert.Equal("new", hit.Metadata["label"]);
        Assert.Equal(1.0, hit.Score, 4);
    }

    [Fact]
    public async Task Delete_RemovesThePoint()
    {
        var (store, collection) = await NewCollectionAsync();
        var id = NewId();
        await store.UpsertAsync(collection, [Record(id, [1f, 0f, 0f, 0f])], Ct);

        await store.DeleteAsync(collection, id, Ct);

        Assert.Empty(await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 5), Ct));
    }

    [Fact]
    public async Task DeleteCollection_UnknownCollection_DoesNotThrow()
    {
        var store = RequireStore();

        await store.DeleteCollectionAsync($"lari-contract-missing-{Guid.NewGuid():N}", Ct);
    }

    [Fact]
    public async Task Delete_UnknownId_DoesNotThrow()
    {
        var (store, collection) = await NewCollectionAsync();

        await store.DeleteAsync(collection, NewId(), Ct);
    }

    [Fact]
    public async Task DeleteByFilter_RemovesOnlyMatches()
    {
        var (store, collection) = await NewCollectionAsync();
        var keep = NewId();
        await store.UpsertAsync(
            collection,
            [
                Record(NewId(), [1f, 0f, 0f, 0f], new() { ["documentId"] = "a" }),
                Record(NewId(), [1f, 0.1f, 0f, 0f], new() { ["documentId"] = "a" }),
                Record(keep, [1f, 0.2f, 0f, 0f], new() { ["documentId"] = "b" }),
            ],
            Ct);

        await store.DeleteByFilterAsync(collection, new Dictionary<string, object> { ["documentId"] = "a" }, Ct);

        var remaining = await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 10), Ct);
        Assert.Equal([keep], remaining.Select(r => r.Id));
    }

    [Fact]
    public async Task DeleteByFilter_EmptyFilter_Throws()
    {
        var (store, collection) = await NewCollectionAsync();
        await store.UpsertAsync(collection, [Record(NewId(), [1f, 0f, 0f, 0f])], Ct);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await store.DeleteByFilterAsync(collection, new Dictionary<string, object>(), Ct));

        Assert.Single(await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 5), Ct));
    }

    [Fact]
    public async Task CreateCollection_Twice_IsIdempotent()
    {
        var (store, collection) = await NewCollectionAsync();
        var id = NewId();
        await store.UpsertAsync(collection, [Record(id, [1f, 0f, 0f, 0f])], Ct);

        await store.CreateCollectionAsync(collection, 4, VectorDistance.Cosine, Ct);

        Assert.Single(await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 5), Ct));
    }

    [Fact]
    public async Task CreateCollection_WithAnotherDimension_Throws()
    {
        var (store, collection) = await NewCollectionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.CreateCollectionAsync(collection, 8, VectorDistance.Cosine, Ct));
    }

    [Fact]
    public async Task CreateCollection_WithAnotherDistance_Throws()
    {
        var (store, collection) = await NewCollectionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await store.CreateCollectionAsync(collection, 4, VectorDistance.Dot, Ct));
    }

    [Fact]
    public async Task Filter_OnAStringValue_Matches()
    {
        var (store, collection) = await NewCollectionAsync();
        var match = NewId();
        await store.UpsertAsync(
            collection,
            [Record(match, [1f, 0f, 0f, 0f], new() { ["kind"] = "note" }), Record(NewId(), [1f, 0.1f, 0f, 0f], new() { ["kind"] = "task" })],
            Ct);

        var results = await SearchWithFilterAsync(store, collection, new Dictionary<string, object> { ["kind"] = "note" });

        Assert.Equal([match], results.Select(r => r.Id));
    }

    [Fact]
    public async Task Filter_OnAnIntegerValue_Matches()
    {
        var (store, collection) = await NewCollectionAsync();
        var match = NewId();
        await store.UpsertAsync(
            collection,
            [Record(match, [1f, 0f, 0f, 0f], new() { ["chunkIndex"] = 2 }), Record(NewId(), [1f, 0.1f, 0f, 0f], new() { ["chunkIndex"] = 3 })],
            Ct);

        var results = await SearchWithFilterAsync(store, collection, new Dictionary<string, object> { ["chunkIndex"] = 2 });

        Assert.Equal([match], results.Select(r => r.Id));
    }

    [Fact]
    public async Task Filter_OnABooleanValue_Matches()
    {
        var (store, collection) = await NewCollectionAsync();
        var match = NewId();
        await store.UpsertAsync(
            collection,
            [Record(match, [1f, 0f, 0f, 0f], new() { ["flag"] = true }), Record(NewId(), [1f, 0.1f, 0f, 0f], new() { ["flag"] = false })],
            Ct);

        var results = await SearchWithFilterAsync(store, collection, new Dictionary<string, object> { ["flag"] = true });

        Assert.Equal([match], results.Select(r => r.Id));
    }

    [Fact]
    public async Task Filter_StringAgainstInteger_DoesNotMatch()
    {
        var (store, collection) = await NewCollectionAsync();
        await store.UpsertAsync(collection, [Record(NewId(), [1f, 0f, 0f, 0f], new() { ["chunkIndex"] = 2 })], Ct);

        var results = await SearchWithFilterAsync(store, collection, new Dictionary<string, object> { ["chunkIndex"] = "2" });

        Assert.Empty(results);
    }

    [Fact]
    public async Task Filter_TwoConditions_AreAnded()
    {
        var (store, collection) = await NewCollectionAsync();
        var match = NewId();
        await store.UpsertAsync(
            collection,
            [
                Record(match, [1f, 0f, 0f, 0f], new() { ["kind"] = "note", ["chunkIndex"] = 1 }),
                Record(NewId(), [1f, 0.1f, 0f, 0f], new() { ["kind"] = "note", ["chunkIndex"] = 2 }),
                Record(NewId(), [1f, 0.2f, 0f, 0f], new() { ["kind"] = "task", ["chunkIndex"] = 1 }),
            ],
            Ct);

        var results = await SearchWithFilterAsync(
            store, collection, new Dictionary<string, object> { ["kind"] = "note", ["chunkIndex"] = 1 });

        Assert.Equal([match], results.Select(r => r.Id));
    }

    [Fact]
    public async Task Metadata_RoundTripsStringIntegerAndBoolean()
    {
        var (store, collection) = await NewCollectionAsync();
        await store.UpsertAsync(
            collection,
            [Record(NewId(), [1f, 0f, 0f, 0f], new() { ["label"] = "alpha", ["chunkIndex"] = 2, ["flag"] = true })],
            Ct);

        var hit = Assert.Single(await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 5), Ct));

        Assert.Equal("alpha", hit.Metadata["label"]);
        Assert.Equal(2L, Convert.ToInt64(hit.Metadata["chunkIndex"]));
        Assert.True(Assert.IsType<bool>(hit.Metadata["flag"]));
        Assert.Equal(3, hit.Metadata.Count);
    }

    [Theory]
    [InlineData("doc-1-0")]
    [InlineData("memory:42")]
    public async Task NonGuidId_RoundTrips(string id)
    {
        var (store, collection) = await NewCollectionAsync();
        await store.UpsertAsync(collection, [Record(id, [1f, 0f, 0f, 0f])], Ct);

        var hit = Assert.Single(await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 5), Ct));
        Assert.Equal(id, hit.Id);

        await store.DeleteAsync(collection, id, Ct);
        Assert.Empty(await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 5), Ct));
    }

    [Fact]
    public async Task GetPoints_ReturnsThePayloadAndTheIdOfUpsertedRecords()
    {
        var (store, collection) = await NewCollectionAsync();
        var first = NewId();
        var second = "not-a-guid-" + Guid.NewGuid().ToString("N");
        await store.UpsertAsync(
            collection,
            [
                Record(first, [1f, 0f, 0f, 0f], new() { ["documentId"] = "doc-1", ["chunkIndex"] = 3, ["content"] = "hello" }),
                Record(second, [0f, 1f, 0f, 0f], new() { ["documentId"] = "doc-2" })
            ],
            Ct);

        var points = await store.GetPointsAsync(collection, [first, second], includeVectors: false, Ct);

        Assert.Equal(2, points.Count);
        var a = points.Single(p => p.Id == first);
        Assert.Equal("doc-1", a.Metadata["documentId"]);
        Assert.Equal(3L, Convert.ToInt64(a.Metadata["chunkIndex"]));
        Assert.Equal("hello", a.Metadata["content"]);
        Assert.Null(a.Vector);
        Assert.Equal("doc-2", points.Single(p => p.Id == second).Metadata["documentId"]);
    }

    [Fact]
    public async Task GetPoints_WithIncludeVectorsReturnsTheVectors()
    {
        var (store, collection) = await NewCollectionAsync();
        var id = NewId();
        // A vector of length one: a store that indexes by cosine distance (Qdrant) keeps the normalized vector, so any other
        // vector comes back scaled to length one.
        await store.UpsertAsync(collection, [Record(id, [0.5f, 0.5f, 0.5f, 0.5f])], Ct);

        var point = Assert.Single(await store.GetPointsAsync(collection, [id], includeVectors: true, Ct));

        Assert.NotNull(point.Vector);
        Assert.Equal([0.5f, 0.5f, 0.5f, 0.5f], point.Vector!.Value.ToArray());
    }

    [Fact]
    public async Task GetPoints_OmitsUnknownIdsAndAnUnknownCollectionIsEmpty()
    {
        var (store, collection) = await NewCollectionAsync();
        var id = NewId();
        await store.UpsertAsync(collection, [Record(id, [1f, 0f, 0f, 0f])], Ct);

        var points = await store.GetPointsAsync(collection, [id, NewId()], includeVectors: false, Ct);

        Assert.Equal(id, Assert.Single(points).Id);
        Assert.Empty(await store.GetPointsAsync(NewName(), [id], includeVectors: false, Ct));
        Assert.Empty(await store.GetPointsAsync(collection, [], includeVectors: false, Ct));
    }

    [Fact]
    public async Task GetCollectionInfo_ReportsPointsAndDimensions()
    {
        var (store, collection) = await NewCollectionAsync();
        await store.UpsertAsync(collection, [Record(NewId(), [1f, 0f, 0f, 0f]), Record(NewId(), [0f, 1f, 0f, 0f])], Ct);

        var info = await store.GetCollectionInfoAsync(collection, Ct);

        Assert.NotNull(info);
        Assert.Equal(4, info!.Dimensions);
        Assert.Equal(VectorDistance.Cosine, info.Distance);
        Assert.Equal(2, info.Points);
        Assert.False(string.IsNullOrWhiteSpace(info.Status));
    }

    [Fact]
    public async Task GetCollectionInfo_OfAnUnknownCollectionIsNull()
    {
        var store = RequireStore();

        Assert.Null(await store.GetCollectionInfoAsync(NewName(), Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewId() => Guid.NewGuid().ToString();

    private static string NewName() => $"ct_{Guid.NewGuid():N}";

    private static ReadOnlyMemory<float> V(params float[] values) => values;

    private static VectorRecord Record(string id, float[] vector, Dictionary<string, object>? metadata = null)
        => new(id, vector, metadata);

    private static async Task<IReadOnlyList<VectorSearchResult>> SearchWithFilterAsync(
        IVectorStore store, string collection, Dictionary<string, object> filter)
        => await store.SearchAsync(collection, new VectorSearchParams(V(1f, 0f, 0f, 0f), Limit: 10, Filter: filter), Ct);

    private async Task<(IVectorStore Store, string Collection)> NewCollectionAsync()
    {
        var store = RequireStore();
        var name = NewName();
        _collections.Add(name);
        await store.CreateCollectionAsync(name, 4, VectorDistance.Cosine, Ct);
        return (store, name);
    }

    private IVectorStore RequireStore()
    {
        if (_store is null)
        {
            Assert.Skip("The vector store is not available in this environment.");
        }

        return _store;
    }
}
