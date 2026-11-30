using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// query logging for implicit feedback.
/// Verifies each RAG search records a tenant-scoped <see cref="QueryLogEntry"/>
/// with the returned chunks' graph ids, ranks and scores, and that recording
/// is best-effort (a throwing store never fails the search).
/// </summary>
public sealed class RagQueryLogTests
{
    [Fact]
    public async Task SearchAsync_RecordsQueryLogWithResultsInOrder()
    {
        var log = new FakeQueryLogStore();
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                Result("first refund paragraph", 0.91, "11111111-1111-1111-1111-111111111111", 0),
                Result("second refund paragraph", 0.72, "11111111-1111-1111-1111-111111111111", 1)
            ]
        };
        var service = CreateService(vectors, log);

        var collection = await CreateCollectionAsync(service);
        var searchResults = await service.SearchAsync(
            collection.Id,
            "tenant-a",
            "refund policy",
            2, cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(log.Entries);
        Assert.Equal("tenant-a", entry.TenantId);
        Assert.Equal("refund policy", entry.Text);
        Assert.Equal(2, entry.Results.Count);
        Assert.Equal("11111111-1111-1111-1111-111111111111-0", entry.Results[0].ChunkId);
        Assert.Equal(0, entry.Results[0].Position);
        Assert.Equal(searchResults[0].Score, entry.Results[0].Score);
        Assert.Equal("11111111-1111-1111-1111-111111111111-1", entry.Results[1].ChunkId);
        Assert.Equal(1, entry.Results[1].Position);
        Assert.Equal(searchResults[1].Score, entry.Results[1].Score);
    }

    [Fact]
    public async Task SearchCollectionAsync_RecordsQueryLog()
    {
        var log = new FakeQueryLogStore();
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                Result("matching chunk", 0.85, "22222222-2222-2222-2222-222222222222", 3)
            ]
        };
        var service = CreateService(vectors, log);

        var collection = await CreateCollectionAsync(service);
        await service.SearchCollectionAsync(
            collection.Name,
            "tenant-a",
            "pricing",
            1, cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(log.Entries);
        Assert.Equal("pricing", entry.Text);
        Assert.Equal("22222222-2222-2222-2222-222222222222-3", entry.Results[0].ChunkId);
        Assert.Equal(0, entry.Results[0].Position);
    }

    [Fact]
    public async Task SearchDocumentAsync_RecordsQueryLog()
    {
        var log = new FakeQueryLogStore();
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                Result("document chunk", 0.78, "33333333-3333-3333-3333-333333333333", 5)
            ]
        };
        var service = CreateService(vectors, log);

        var collection = await CreateCollectionAsync(service);
        var document = await service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand(
                "Doc",
                null,
                [],
                3,
                "doc.txt",
                "text/plain",
                "content"), cancellationToken: TestContext.Current.CancellationToken);

        await service.SearchDocumentAsync(
            document.Id,
            "tenant-a",
            "subject",
            1, cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(log.Entries);
        Assert.Equal($"33333333-3333-3333-3333-333333333333-5", entry.Results[0].ChunkId);
    }

    [Fact]
    public async Task SearchAsync_ResultWithoutChunkMetadata_StillRecordsQueryLog()
    {
        var log = new FakeQueryLogStore();
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                new VectorSearchResult(
                    Guid.CreateVersion7().ToString(),
                    0.60,
                    new Dictionary<string, object>
                    {
                        [RagMetadataKeys.Content] = "memory-only result"
                    })
            ]
        };
        var service = CreateService(vectors, log);

        var collection = await CreateCollectionAsync(service);
        await service.SearchAsync(
            collection.Id,
            "tenant-a",
            "query",
            1, cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(log.Entries);
        var result = Assert.Single(entry.Results);
        Assert.Null(result.ChunkId);
        Assert.Equal(0, result.Position);
    }

    [Fact]
    public async Task SearchAsync_ThrowingQueryLogStore_DoesNotFailSearch()
    {
        var log = new FakeQueryLogStore { ThrowOnRecord = true };
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                Result("still returned", 0.95, "44444444-4444-4444-4444-444444444444", 0)
            ]
        };
        var service = CreateService(vectors, log);

        var collection = await CreateCollectionAsync(service);
        var results = await service.SearchAsync(
            collection.Id,
            "tenant-a",
            "query",
            1, cancellationToken: TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.Equal("still returned", result.Content);
        Assert.Equal(1, log.RecordCount);
    }

    [Fact]
    public async Task SearchAsync_EmptyResults_StillRecordsQueryLog()
    {
        var log = new FakeQueryLogStore();
        var service = CreateService(new TestVectorStore(), log);

        var collection = await CreateCollectionAsync(service);
        await service.SearchAsync(
            collection.Id,
            "tenant-a",
            "nothing matches",
            1, cancellationToken: TestContext.Current.CancellationToken);

        var entry = Assert.Single(log.Entries);
        Assert.Equal("nothing matches", entry.Text);
        Assert.Empty(entry.Results);
    }

    /// <summary>
    /// R2.4: when the effective
    /// <see cref="QueryLogEnabled"/> is false the search still runs but no
    /// <c>:QueryLog</c> entry is recorded.
    /// </summary>
    [Fact]
    public async Task SearchAsync_WhenQueryLogDisabledOnCollection_DoesNotRecord()
    {
        var log = new FakeQueryLogStore();
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                Result("chunk", 0.80, "55555555-5555-5555-5555-555555555555", 1)
            ]
        };
        var catalog = new InMemoryRagCatalogStore();
        var collection = Collection(queryLogEnabled: false);
        await catalog.UpsertCollectionAsync(
            collection, TestContext.Current.CancellationToken);

        var service = CreateService(
            catalog,
            vectors,
            log,
            CreateResolver(catalog));

        var results = await service.SearchAsync(
            collection.Id,
            "tenant-a",
            "query",
            1, cancellationToken: TestContext.Current.CancellationToken);

        var result = Assert.Single(results);
        Assert.Equal("chunk", result.Content);
        Assert.Empty(log.Entries);
    }

    [Fact]
    public async Task SearchAsync_WhenQueryLogEnabledOnCollectionWithResolver_Records()
    {
        var log = new FakeQueryLogStore();
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                Result("chunk", 0.80, "66666666-6666-6666-6666-666666666666", 0)
            ]
        };
        var catalog = new InMemoryRagCatalogStore();
        var collection = Collection(queryLogEnabled: true);
        await catalog.UpsertCollectionAsync(
            collection, TestContext.Current.CancellationToken);

        var service = CreateService(
            catalog,
            vectors,
            log,
            CreateResolver(catalog));

        await service.SearchAsync(
            collection.Id,
            "tenant-a",
            "query",
            1, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(log.Entries);
    }

    /// <summary>
    /// R2.4: without a resolver the fallback gate still honors the
    /// collection's own <see cref="QueryLogEnabled"/>.
    /// </summary>
    [Fact]
    public async Task SearchAsync_WithoutResolver_RespectsCollectionQueryLogToggle()
    {
        var log = new FakeQueryLogStore();
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                Result("chunk", 0.80, "77777777-7777-7777-7777-777777777777", 2)
            ]
        };
        var catalog = new InMemoryRagCatalogStore();
        var collection = Collection(queryLogEnabled: false);
        await catalog.UpsertCollectionAsync(
            collection, TestContext.Current.CancellationToken);

        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new StubChunker(
            [
                new TextChunk("content", "content".Length, null)
            ]),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 100,
            queryLogStore: log);

        await service.SearchAsync(
            collection.Id,
            "tenant-a",
            "query",
            1, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Empty(log.Entries);
    }

    private static RagCollectionRecord Collection(bool queryLogEnabled)
        => new()
        {
            Id = Guid.NewGuid(),
            TenantId = "tenant-a",
            Name = "Docs",
            Description = string.Empty,
            VectorStoreName = "qdrant",
            EmbeddingDimensions = 2,
            IsEnabled = true,
            QueryLogEnabled = queryLogEnabled,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

    private static IRagSearchConfigResolver CreateResolver(IRagCatalogStore catalog)
    {
        // The module-derived default only enables the vector source for a tenant that enabled a vector storage module.
        var vectorModule = new ModuleDescriptor("in-memory-vector", ModuleCategory.VectorStorage, "In-memory vector");
        var enablement = new InMemoryModuleEnablementStore();
        enablement.UpsertAsync(
            new ModuleEnablementRecord("tenant-a", vectorModule.Name, true, DateTimeOffset.UtcNow, "test"),
            TestContext.Current.CancellationToken).AsTask().GetAwaiter().GetResult();
        return new DefaultRagSearchConfigResolver(
            new ModuleDerivedSearchConfigProvider(new InMemoryModuleRegistry([vectorModule]), enablement),
            catalog,
            new InMemoryRagPolicyStore());
    }

    private static async Task<RagCollectionRecord> CreateCollectionAsync(
        DefaultRagManagementService service)
        => await service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2), cancellationToken: TestContext.Current.CancellationToken);

    private static DefaultRagManagementService CreateService(
        TestVectorStore vectors,
        FakeQueryLogStore log)
        => CreateService(new InMemoryRagCatalogStore(), vectors, log, resolver: null);

    private static DefaultRagManagementService CreateService(
        IRagCatalogStore catalog,
        TestVectorStore vectors,
        FakeQueryLogStore log,
        IRagSearchConfigResolver? resolver)
        => new(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new StubChunker(
            [
                new TextChunk("content", "content".Length, null)
            ]),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 100,
            queryLogStore: log,
            configResolver: resolver);

    private static VectorSearchResult Result(
        string content,
        double score,
        string documentId,
        int chunkIndex)
        => new(
            Guid.CreateVersion7().ToString(),
            score,
            new Dictionary<string, object>
            {
                [RagMetadataKeys.Content] = content,
                [RagMetadataKeys.DocumentId] = documentId,
                [RagMetadataKeys.ChunkIndex] = chunkIndex
            });
}

internal sealed class FakeQueryLogStore : IQueryLogStore
{
    public List<QueryLogEntry> Entries { get; } = [];
    public int RecordCount { get; private set; }
    public bool ThrowOnRecord { get; init; }

    public ModuleCategory? RequiredCategory => ModuleCategory.GraphStorage;

    public Task RecordSearchAsync(
        QueryLogEntry entry,
        CancellationToken cancellationToken = default)
    {
        RecordCount++;
        if (ThrowOnRecord)
        {
            throw new InvalidOperationException("query log store unavailable");
        }
        Entries.Add(entry);
        return Task.CompletedTask;
    }
}
