using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

public sealed class RagDeletionReconcilerTests
{
    [Fact]
    public async Task ReconcileAsync_RetriesDocumentsLeftInDeleting()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var collection = await SeedCollectionAsync(catalog, "tenant-a");
        var document = await SeedDocumentAsync(catalog, collection, RagDocumentStatus.Deleting, "chunk-1");
        var tenants = await TenantsAsync("tenant-a");
        var reconciler = new RagDeletionReconciler(
            CreateService(catalog, vectors), tenants, NullLogger<RagDeletionReconciler>.Instance);

        await reconciler.ReconcileAsync(TestContext.Current.CancellationToken);

        Assert.Null(await catalog.GetDocumentAsync(document.Id, "tenant-a", TestContext.Current.CancellationToken));
        var filter = Assert.Single(vectors.DeletedFilters);
        Assert.Equal(document.Id.ToString(), filter[RagMetadataKeys.DocumentId]);
    }

    [Fact]
    public async Task ReconcileDeletionsAsync_LeavesReadyDocumentsAlone()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var collection = await SeedCollectionAsync(catalog, "tenant-a");
        var ready = await SeedDocumentAsync(catalog, collection, RagDocumentStatus.Ready, "chunk-1");
        var service = CreateService(catalog, vectors);

        var completed = await service.ReconcileDeletionsAsync("tenant-a", TestContext.Current.CancellationToken);

        Assert.Equal(0, completed);
        Assert.NotNull(await catalog.GetDocumentAsync(ready.Id, "tenant-a", TestContext.Current.CancellationToken));
        Assert.Empty(vectors.DeletedFilters);
    }

    [Fact]
    public async Task ReconcileAsync_OneFailingDocumentDoesNotStopTheOthers()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var collection = await SeedCollectionAsync(catalog, "tenant-a");
        var bad = await SeedDocumentAsync(catalog, collection, RagDocumentStatus.Deleting, "bad");
        var good = await SeedDocumentAsync(catalog, collection, RagDocumentStatus.Deleting, "good");
        var service = CreateService(catalog, vectors, new ThrowingKeywordBackend("bad"));

        var completed = await service.ReconcileDeletionsAsync("tenant-a", TestContext.Current.CancellationToken);

        Assert.Equal(1, completed);
        Assert.Null(await catalog.GetDocumentAsync(good.Id, "tenant-a", TestContext.Current.CancellationToken));
        var remaining = await catalog.GetDocumentAsync(bad.Id, "tenant-a", TestContext.Current.CancellationToken);
        Assert.Equal(RagDocumentStatus.Deleting, remaining!.Status);
    }

    [Fact]
    public async Task ReconcileAsync_SkipsAFailingTenantAndContinuesWithTheNext()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore();
        var collection = await SeedCollectionAsync(catalog, "tenant-b");
        var document = await SeedDocumentAsync(catalog, collection, RagDocumentStatus.Deleting, "chunk-1");
        var tenants = await TenantsAsync("tenant-a", "tenant-b");
        var reconciler = new RagDeletionReconciler(
            new FailingForTenantService(CreateService(catalog, vectors), "tenant-a"),
            tenants,
            NullLogger<RagDeletionReconciler>.Instance);

        await reconciler.ReconcileAsync(TestContext.Current.CancellationToken);

        Assert.Null(await catalog.GetDocumentAsync(document.Id, "tenant-b", TestContext.Current.CancellationToken));
    }

    private static DefaultRagManagementService CreateService(
        InMemoryRagCatalogStore catalog,
        TestVectorStore vectors,
        IKeywordRetrievalBackend? keyword = null)
        => new(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2,
            keywordBackend: keyword);

    private static async Task<InMemoryTenantStore> TenantsAsync(params string[] ids)
    {
        var store = new InMemoryTenantStore();
        foreach (var id in ids)
        {
            await store.CreateAsync(
                new Tenant(id, id, TenantStatus.Active, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                TestContext.Current.CancellationToken);
        }

        return store;
    }

    private static async Task<RagCollectionRecord> SeedCollectionAsync(InMemoryRagCatalogStore catalog, string tenantId)
    {
        var now = DateTimeOffset.UtcNow;
        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = "Docs",
            Description = string.Empty,
            VectorStoreName = "lari-docs",
            EmbeddingDimensions = 2,
            IsEnabled = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        await catalog.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);
        return collection;
    }

    private static async Task<RagDocumentRecord> SeedDocumentAsync(
        InMemoryRagCatalogStore catalog,
        RagCollectionRecord collection,
        RagDocumentStatus status,
        string chunkId)
    {
        var now = DateTimeOffset.UtcNow;
        var document = new RagDocumentRecord(
            Guid.CreateVersion7(),
            collection.TenantId,
            collection.Id,
            "Doc",
            string.Empty,
            [],
            3,
            "doc.txt",
            "text/plain",
            "content",
            status,
            [chunkId],
            null,
            now,
            now);
        await catalog.UpsertDocumentAsync(document, TestContext.Current.CancellationToken);
        return document;
    }

    private sealed class ThrowingKeywordBackend(string failingChunkId) : IKeywordRetrievalBackend
    {
        public Task IndexAsync(
            string collectionName,
            string chunkId,
            string content,
            IDictionary<string, object>? metadata = null,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
            => chunkId == failingChunkId
                ? throw new InvalidOperationException("Simulated keyword backend failure.")
                : Task.CompletedTask;

        public Task<IReadOnlyList<RankedResult>> SearchAsync(
            string collectionName,
            string query,
            int limit,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RankedResult>>([]);
    }

    private sealed class FailingForTenantService(IRagManagementService inner, string failingTenantId) : IRagManagementService
    {
        public ValueTask<int> ReconcileDeletionsAsync(string tenantId, CancellationToken cancellationToken = default)
            => tenantId == failingTenantId
                ? throw new InvalidOperationException("Simulated tenant failure.")
                : inner.ReconcileDeletionsAsync(tenantId, cancellationToken);

        public ValueTask<RagCollectionRecord> CreateCollectionAsync(string tenantId, SaveRagCollectionCommand command, CancellationToken cancellationToken = default)
            => inner.CreateCollectionAsync(tenantId, command, cancellationToken);

        public ValueTask<RagCollectionRecord?> UpdateCollectionAsync(Guid id, string tenantId, SaveRagCollectionCommand command, CancellationToken cancellationToken = default)
            => inner.UpdateCollectionAsync(id, tenantId, command, cancellationToken);

        public ValueTask<bool> DeleteCollectionAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.DeleteCollectionAsync(id, tenantId, cancellationToken);

        public ValueTask<RagDocumentRecord> AddDocumentAsync(Guid collectionId, string tenantId, SaveRagDocumentCommand command, CancellationToken cancellationToken = default)
            => inner.AddDocumentAsync(collectionId, tenantId, command, cancellationToken);

        public ValueTask<RagDocumentRecord> AddDocumentAsync(Guid collectionId, string tenantId, SaveRagDocumentCommand command, ChunkingOptions? chunkingOptions, CancellationToken cancellationToken = default)
            => inner.AddDocumentAsync(collectionId, tenantId, command, chunkingOptions, cancellationToken);

        public ValueTask<RagDocumentRecord?> UpdateDocumentAsync(Guid id, string tenantId, SaveRagDocumentCommand command, CancellationToken cancellationToken = default)
            => inner.UpdateDocumentAsync(id, tenantId, command, cancellationToken);

        public ValueTask<RagDocumentRecord?> UpdateDocumentAsync(Guid id, string tenantId, SaveRagDocumentCommand command, ChunkingOptions? chunkingOptions, CancellationToken cancellationToken = default)
            => inner.UpdateDocumentAsync(id, tenantId, command, chunkingOptions, cancellationToken);

        public ValueTask<bool> DeleteDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.DeleteDocumentAsync(id, tenantId, cancellationToken);

        public ValueTask<IReadOnlyList<RagQueryResult>> SearchAsync(Guid collectionId, string tenantId, string query, int limit = 5, CancellationToken cancellationToken = default)
            => inner.SearchAsync(collectionId, tenantId, query, limit, cancellationToken);

        public ValueTask<IReadOnlyList<RagQueryResult>> SearchCollectionAsync(string collectionName, string tenantId, string query, int limit = 5, AgentId? agentId = null, CancellationToken cancellationToken = default)
            => inner.SearchCollectionAsync(collectionName, tenantId, query, limit, agentId, cancellationToken);

        public ValueTask<(RagDocumentRecord Document, IReadOnlyList<RagQueryResult> Results)> SearchDocumentAsync(Guid documentId, string tenantId, string query, int limit = 5, AgentId? agentId = null, CancellationToken cancellationToken = default)
            => inner.SearchDocumentAsync(documentId, tenantId, query, limit, agentId, cancellationToken);
    }
}
