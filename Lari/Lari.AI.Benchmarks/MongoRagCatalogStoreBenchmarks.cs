using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Persistence.MongoDB.Rag;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("Infra")]
public class MongoRagCatalogStoreBenchmarks : IAsyncDisposable
{
    private ContainerFixture _fixture = null!;
    private MongoRagCatalogStore _store = null!;
    private RagCollectionRecord _collection = null!;
    private readonly Guid _collectionId = Guid.NewGuid();
    private bool _disposed;

    [GlobalSetup]
    public async Task Setup()
    {
        _fixture = new ContainerFixture();
        await _fixture.StartMongoAsync();
        var db = _fixture.GetMongoDatabase("rag_bench");
        _store = new MongoRagCatalogStore(db);
        await _store.MigrateAsync(default);

        var now = DateTimeOffset.UtcNow;
        _collection = new RagCollectionRecord
        {
            Id = _collectionId,
            TenantId = "tenant-1",
            Name = "test-collection",
            Description = "description",
            VectorStoreName = "memory://local",
            EmbeddingDimensions = 1536,
            IsEnabled = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        await _store.UpsertCollectionAsync(_collection);
    }

    [Benchmark(Baseline = true)]
    public async Task GetCollection()
        => await _store.GetCollectionAsync(_collectionId, "tenant-1");

    [Benchmark]
    public async Task ListCollections()
        => await _store.ListCollectionsAsync("tenant-1");

    [Benchmark]
    public async Task UpsertDocument()
    {
        var doc = new RagDocumentRecord(
            Guid.NewGuid(), "tenant-1", _collectionId,
            "title", "description", Array.Empty<string>(),
            1, "file.txt", "text/plain", "content",
            RagDocumentStatus.Ready, Array.Empty<string>(),
            null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        await _store.UpsertDocumentAsync(doc);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _fixture.DisposeAsync();
    }
}
