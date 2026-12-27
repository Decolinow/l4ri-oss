using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.VectorStorage.InMemory.Storage;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

public sealed class InMemoryVectorStoreTests
{
    [Fact]
    public async Task Search_ReturnsEqualScoresInTheOrderTheRecordsWereAdded()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new InMemoryVectorStore();
        await store.CreateCollectionAsync("c", 2, cancellationToken: ct);
        var ids = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid().ToString()).ToArray();
        await store.UpsertAsync("c", ids.Select(id => new VectorRecord(id, new float[] { 1, 0 })), ct);
        // Writing a record again keeps its place.
        await store.UpsertAsync("c", [new VectorRecord(ids[0], new float[] { 1, 0 })], ct);

        var results = await store.SearchAsync("c", new VectorSearchParams(new float[] { 1, 0 }, Limit: 20), ct);

        Assert.Equal(ids, results.Select(result => result.Id));
    }

    [Fact]
    public async Task CreateCollectionAsync_WithADifferentDimension_Throws()
    {
        var store = new InMemoryVectorStore();
        await store.CreateCollectionAsync("c", 3, cancellationToken: TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CreateCollectionAsync("c", 4, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("3", exception.Message);
        Assert.Contains("4", exception.Message);
    }

    [Fact]
    public async Task CreateCollectionAsync_WithTheSameParameters_IsANoOpAndKeepsTheRecords()
    {
        var store = new InMemoryVectorStore();
        await store.CreateCollectionAsync("c", 3, cancellationToken: TestContext.Current.CancellationToken);
        await store.UpsertAsync("c", [new VectorRecord("a", new float[] { 1, 0, 0 })], TestContext.Current.CancellationToken);

        await store.CreateCollectionAsync("c", 3, cancellationToken: TestContext.Current.CancellationToken);

        var results = await store.SearchAsync("c", new VectorSearchParams(new float[] { 1, 0, 0 }), TestContext.Current.CancellationToken);
        Assert.Single(results);
    }

    [Fact]
    public async Task CreateCollectionAsync_WithADifferentDistance_Throws()
    {
        var store = new InMemoryVectorStore();
        await store.CreateCollectionAsync("c", 3, VectorDistance.Cosine, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CreateCollectionAsync("c", 3, VectorDistance.Dot, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Upsert_WithAWrongDimension_Throws()
    {
        var store = new InMemoryVectorStore();
        await store.CreateCollectionAsync("c", 3, cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.UpsertAsync("c", [new VectorRecord("a", new float[] { 1, 0 })], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Search_WithAWrongDimension_Throws()
    {
        var store = new InMemoryVectorStore();
        await store.CreateCollectionAsync("c", 3, cancellationToken: TestContext.Current.CancellationToken);
        await store.UpsertAsync("c", [new VectorRecord("a", new float[] { 1, 0, 0 })], TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SearchAsync("c", new VectorSearchParams(new float[] { 1, 0 }), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Upsert_ToAnImplicitCollection_TakesTheFirstRecordsDimension()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync("c", [new VectorRecord("a", new float[] { 1, 0, 0 })], TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.UpsertAsync("c", [new VectorRecord("b", new float[] { 1, 0 })], TestContext.Current.CancellationToken));
        await store.CreateCollectionAsync("c", 3, cancellationToken: TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.CreateCollectionAsync("c", 2, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteByFilterAsync_RemovesEveryMatchingRecordAndOnlyThose()
    {
        var store = new InMemoryVectorStore();
        await store.UpsertAsync(
            "c",
            [
                new VectorRecord("a", new float[] { 1, 0 }, new Dictionary<string, object> { ["documentId"] = "d1" }),
                new VectorRecord("b", new float[] { 1, 0 }, new Dictionary<string, object> { ["documentId"] = "d1" }),
                new VectorRecord("c", new float[] { 1, 0 }, new Dictionary<string, object> { ["documentId"] = "d2" })
            ],
            TestContext.Current.CancellationToken);

        await store.DeleteByFilterAsync("c", new Dictionary<string, object> { ["documentId"] = "d1" }, TestContext.Current.CancellationToken);

        var results = await store.SearchAsync("c", new VectorSearchParams(new float[] { 1, 0 }), TestContext.Current.CancellationToken);
        Assert.Equal("c", Assert.Single(results).Id);
    }

    [Fact]
    public async Task DeleteByFilterAsync_WithAnEmptyFilter_ThrowsAndAnUnknownCollectionIsANoOp()
    {
        var store = new InMemoryVectorStore();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.DeleteByFilterAsync("c", new Dictionary<string, object>(), TestContext.Current.CancellationToken));
        await store.DeleteByFilterAsync("unknown", new Dictionary<string, object> { ["documentId"] = "d1" }, TestContext.Current.CancellationToken);
    }
}
