using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.VectorStorage.Qdrant.Storage;
using Qdrant.Client;
using Xunit;

namespace Lari.AI.VectorStorage.Qdrant.Tests;

/// <summary>A store built by the factory owns its client and closes it; a store over a client of the caller leaves it open.</summary>
[Collection("QdrantStoreMetrics")]
public sealed class QdrantVectorStoreDisposalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static VectorSearchParams Probe => new(new[] { 1f }, Limit: 1);

    [Fact]
    public async Task AStoreOfTheFactory_ClosesItsClientWhenDisposed()
    {
        var store = new QdrantVectorStoreFactory().CreateStore(
            "qdrant", new Dictionary<string, string> { ["Host"] = "127.0.0.1", ["Port"] = "1" });

        var disposable = Assert.IsAssignableFrom<IDisposable>(store);
        disposable.Dispose();

        var error = await Record.ExceptionAsync(() => store.SearchAsync("collection", Probe, Ct));
        Assert.IsType<ObjectDisposedException>(error);
    }

    [Fact]
    public async Task AStoreOverTheCallersClient_LeavesItOpen()
    {
        using var client = new QdrantClient("127.0.0.1", 1, https: false);
        var store = new QdrantVectorStore(client);

        ((IDisposable)store).Dispose();

        var error = await Record.ExceptionAsync(() => client.CollectionExistsAsync("collection", Ct));
        Assert.IsNotType<ObjectDisposedException>(error);
    }
}
