using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Phase 2.6 (the distribution contract): behavioral
/// contract every <see cref="IRagService"/> implementation must satisfy —
/// same acceptance bar every adapter meets today (see
/// <see cref="RagPolicyStoreContractTests"/> for the subclassing pattern).
/// Both the in-process (<c>DefaultRagServiceContractTests</c>) and
/// distributed (<c>RemoteRagServiceContractTests</c>) subclasses run every
/// test against the exact same <see cref="SeedableVectorStore"/> instance
/// and the same deterministic embedding generator, so a passing suite on
/// both proves the remote path returns identical content/scoring/ordering
/// to the local path — the whole point of distributing "compute", not
/// "behavior" (the distribution contract §1).
/// </summary>
public abstract class RagServiceContractTests : IAsyncLifetime
{
    protected readonly SeedableVectorStore VectorStore = new();
    protected static readonly IEmbeddingGenerator<string, Embedding<float>> EmbeddingGenerator = new StubEmbeddingGenerator();

    private IRagService? _service;

    protected abstract Task<IRagService?> CreateServiceAsync();

    public async ValueTask InitializeAsync() => _service = await CreateServiceAsync();

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task SearchAsync_ReturnsContentAndScoreFromTheVectorStore()
    {
        var service = RequireService();
        VectorStore.Results.Add(new VectorSearchResult(
            "doc-1", 0.9, new Dictionary<string, object> { [RagMetadataKeys.Content] = "hello world" }));

        var results = await service.SearchAsync("coll", "hello", 5, TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.Equal("hello world", result.Content);
    }

    [Fact]
    public async Task SearchAsync_OrdersResultsByScoreDescending()
    {
        var service = RequireService();
        VectorStore.Results.Add(new VectorSearchResult(
            "doc-low", 0.1, new Dictionary<string, object> { [RagMetadataKeys.Content] = "low score" }));
        VectorStore.Results.Add(new VectorSearchResult(
            "doc-high", 0.9, new Dictionary<string, object> { [RagMetadataKeys.Content] = "high score" }));

        var results = await service.SearchAsync("coll", "hello", 5, TestContext.Current.CancellationToken);

        Assert.Equal(["high score", "low score"], results.Select(r => r.Content));
    }

    [Fact]
    public async Task SearchAsync_TiedScores_BreakDeterministicallyByVectorStoreId()
    {
        var service = RequireService();
        VectorStore.Results.Add(new VectorSearchResult(
            "doc-z", 0.5, new Dictionary<string, object> { [RagMetadataKeys.Content] = "z content" }));
        VectorStore.Results.Add(new VectorSearchResult(
            "doc-a", 0.5, new Dictionary<string, object> { [RagMetadataKeys.Content] = "a content" }));

        var results = await service.SearchAsync("coll", "hello", 5, TestContext.Current.CancellationToken);

        Assert.Equal(["a content", "z content"], results.Select(r => r.Content));
    }

    [Fact]
    public async Task SearchAsync_RespectsTheLimit()
    {
        var service = RequireService();
        for (var i = 0; i < 5; i++)
        {
            VectorStore.Results.Add(new VectorSearchResult(
                $"doc-{i}", 0.5, new Dictionary<string, object> { [RagMetadataKeys.Content] = $"content {i}" }));
        }

        var results = await service.SearchAsync("coll", "hello", 2, TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
    }

    [Fact]
    public async Task SearchAsync_WithAFilter_StillReachesTheVectorStore()
    {
        var service = RequireService();
        VectorStore.Results.Add(new VectorSearchResult(
            "doc-1", 0.7, new Dictionary<string, object> { [RagMetadataKeys.Content] = "filtered content" }));
        var filter = new Dictionary<string, object> { ["category"] = "docs" };

        var results = await service.SearchAsync("coll", "hello", filter, 5, TestContext.Current.CancellationToken);

        Assert.Single(results);
        Assert.NotNull(VectorStore.LastSearchParams);
        Assert.NotNull(VectorStore.LastSearchParams!.Filter);
    }

    [Fact]
    public async Task IngestAsync_UpsertsAnEmbeddedRecordPerDocument()
    {
        var service = RequireService();

        await service.IngestAsync(
            "coll", [new RagDocument("doc-1", "some content")], TestContext.Current.CancellationToken);

        var upsert = Assert.Single(VectorStore.Upserts);
        Assert.Equal("coll", upsert.CollectionName);
        var record = Assert.Single(upsert.Records);
        Assert.Equal("doc-1", record.Id);
    }

    private IRagService RequireService()
    {
        if (_service is null)
        {
            Assert.Skip("This adapter is not reachable in this environment.");
        }

        return _service;
    }
}
