using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// the Mongo/Redis RAG catalog and the vector
/// store (Qdrant or another <see cref="IVectorStore"/>) are two separate
/// systems with no distributed transaction between them. These tests pin the
/// compensation/ordering fixes in <see cref="DefaultRagManagementService"/>
/// that close the specific failure modes the audit identified: an orphaned
/// vector-store collection with no catalog record, and a catalog record
/// pointing at a vector-store collection/chunks that no longer exist (the
/// dangerous case — searches against it would silently return nothing
/// forever, with no visible error).
/// </summary>
public sealed class RagManagementConsistencyTests
{
    [Fact]
    public async Task CreateCollectionAsync_WhenCatalogWriteFails_CompensatesTheVectorStoreCollection()
    {
        var vectors = new FaultInjectableVectorStore();
        var catalog = new FaultInjectableRagCatalogStore(new InMemoryRagCatalogStore())
        {
            FailUpsertCollection = true
        };
        var service = new DefaultRagManagementService(
            catalog, vectors, new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(), defaultEmbeddingDimensions: 2);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateCollectionAsync(
            "tenant-a",
            new SaveRagCollectionCommand("Docs", null, 2),
            TestContext.Current.CancellationToken).AsTask());

        Assert.Single(vectors.CreatedCollectionNames);
        Assert.Single(vectors.DeletedCollectionNames);
        Assert.Equal(vectors.CreatedCollectionNames[0], vectors.DeletedCollectionNames[0]);
    }

    [Fact]
    public async Task DeleteCollectionAsync_WhenVectorStoreDeleteFails_StillRemovesTheCatalogRecordAndReturnsTrue()
    {
        // The catalog record — what every other read checks — must be gone
        // even if the vector-store side fails, so a search can never again
        // silently return nothing against a "still registered" collection
        // that's actually missing its vectors. The reverse bug (this test
        // guards against) is worse: a catalog entry outliving its vector data.
        var vectors = new FaultInjectableVectorStore { FailDeleteCollection = true };
        var catalog = new InMemoryRagCatalogStore();
        var service = new DefaultRagManagementService(
            catalog, vectors, new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(), defaultEmbeddingDimensions: 2);
        var collection = await service.CreateCollectionAsync(
            "tenant-a", new SaveRagCollectionCommand("Docs", null, 2), TestContext.Current.CancellationToken);

        var deleted = await service.DeleteCollectionAsync(collection.Id, "tenant-a", TestContext.Current.CancellationToken);

        Assert.True(deleted);
        Assert.Null(await catalog.GetCollectionAsync(collection.Id, "tenant-a", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DeleteCollectionAsync_CatalogRecordRemovedBeforeVectorStoreDeleteIsAttempted()
    {
        var vectors = new FaultInjectableVectorStore();
        var catalog = new InMemoryRagCatalogStore();
        var service = new DefaultRagManagementService(
            catalog, vectors, new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(), defaultEmbeddingDimensions: 2);
        var collection = await service.CreateCollectionAsync(
            "tenant-a", new SaveRagCollectionCommand("Docs", null, 2), TestContext.Current.CancellationToken);

        await service.DeleteCollectionAsync(collection.Id, "tenant-a", TestContext.Current.CancellationToken);

        Assert.Single(vectors.DeletedCollectionNames);
        Assert.Equal(collection.VectorStoreName, vectors.DeletedCollectionNames[0]);
    }

    [Fact]
    public async Task DeleteDocumentAsync_WhenChunkDeleteFailsOnce_KeepsADeletingRecordAndTheRetryRemovesEverything()
    {
        var vectors = new FaultInjectableVectorStore { FailDeleteByFilterCalls = 1 };
        var catalog = new InMemoryRagCatalogStore();
        var service = new DefaultRagManagementService(
            catalog, vectors, new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(), defaultEmbeddingDimensions: 2);
        var collection = await service.CreateCollectionAsync(
            "tenant-a", new SaveRagCollectionCommand("Docs", null, 2), TestContext.Current.CancellationToken);
        var document = await AddDocumentAsync(service, collection);

        Assert.True(await service.DeleteDocumentAsync(document.Id, "tenant-a", TestContext.Current.CancellationToken));
        var pending = await catalog.GetDocumentAsync(document.Id, "tenant-a", TestContext.Current.CancellationToken);
        Assert.Equal(RagDocumentStatus.Deleting, pending!.Status);

        Assert.True(await service.DeleteDocumentAsync(document.Id, "tenant-a", TestContext.Current.CancellationToken));
        Assert.Null(await catalog.GetDocumentAsync(document.Id, "tenant-a", TestContext.Current.CancellationToken));
        Assert.Equal(2, vectors.DeleteByFilterCalls);
    }

    [Fact]
    public async Task DeleteDocumentAsync_WhenTheGraphDeleteFails_KeepsADeletingRecord()
    {
        var vectors = new FaultInjectableVectorStore();
        var catalog = new InMemoryRagCatalogStore();
        var graph = new FakeGraphDocumentStore { ThrowOnDelete = true };
        var service = new DefaultRagManagementService(
            catalog, vectors, new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(), defaultEmbeddingDimensions: 2, graphDocumentStore: graph);
        var collection = await service.CreateCollectionAsync(
            "tenant-a", new SaveRagCollectionCommand("Docs", null, 2), TestContext.Current.CancellationToken);
        var document = await AddDocumentAsync(service, collection);

        Assert.True(await service.DeleteDocumentAsync(document.Id, "tenant-a", TestContext.Current.CancellationToken));

        var pending = await catalog.GetDocumentAsync(document.Id, "tenant-a", TestContext.Current.CancellationToken);
        Assert.Equal(RagDocumentStatus.Deleting, pending!.Status);
    }

    [Fact]
    public async Task SearchDocumentAsync_OnADeletingDocument_Throws()
    {
        var vectors = new FaultInjectableVectorStore { FailDeleteByFilterCalls = 1 };
        var catalog = new InMemoryRagCatalogStore();
        var service = new DefaultRagManagementService(
            catalog, vectors, new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(), defaultEmbeddingDimensions: 2);
        var collection = await service.CreateCollectionAsync(
            "tenant-a", new SaveRagCollectionCommand("Docs", null, 2), TestContext.Current.CancellationToken);
        var document = await AddDocumentAsync(service, collection);
        await service.DeleteDocumentAsync(document.Id, "tenant-a", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SearchDocumentAsync(
            document.Id, "tenant-a", "refund", 5, cancellationToken: TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task UpdateDocumentAsync_OnADeletingDocument_ReturnsNull()
    {
        var vectors = new FaultInjectableVectorStore { FailDeleteByFilterCalls = 1 };
        var catalog = new InMemoryRagCatalogStore();
        var service = new DefaultRagManagementService(
            catalog, vectors, new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(), defaultEmbeddingDimensions: 2);
        var collection = await service.CreateCollectionAsync(
            "tenant-a", new SaveRagCollectionCommand("Docs", null, 2), TestContext.Current.CancellationToken);
        var document = await AddDocumentAsync(service, collection);
        await service.DeleteDocumentAsync(document.Id, "tenant-a", TestContext.Current.CancellationToken);

        var updated = await service.UpdateDocumentAsync(
            document.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "new content"),
            TestContext.Current.CancellationToken);

        Assert.Null(updated);
    }

    private static ValueTask<RagDocumentRecord> AddDocumentAsync(DefaultRagManagementService service, RagCollectionRecord collection)
        => service.AddDocumentAsync(
            collection.Id,
            "tenant-a",
            new SaveRagDocumentCommand("Doc", null, [], 3, "doc.txt", "text/plain", "Customers can request a refund."),
            TestContext.Current.CancellationToken);

    private sealed class FaultInjectableVectorStore : IVectorStore
    {
        private readonly HashSet<string> _held = [];

        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
        {
            lock (_held)
            {
                return Task.FromResult<IReadOnlyList<VectorPoint>>(ids
                    .Where(_held.Contains)
                    .Select(id => new VectorPoint(id, new Dictionary<string, object>()))
                    .ToList());
            }
        }

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public List<string> CreatedCollectionNames { get; } = [];
        public List<string> DeletedCollectionNames { get; } = [];
        public bool FailDeleteCollection { get; init; }
        public int FailDeleteByFilterCalls { get; init; }
        public int DeleteByFilterCalls { get; private set; }

        public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
        {
            lock (_held)
            {
                foreach (var record in records)
                {
                    _held.Add(record.Id);
                }
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VectorSearchResult>>([]);

        public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
        {
            DeleteByFilterCalls++;
            return DeleteByFilterCalls <= FailDeleteByFilterCalls
                ? throw new InvalidOperationException("Simulated vector store failure.")
                : Task.CompletedTask;
        }

        public Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
        {
            CreatedCollectionNames.Add(collectionName);
            return Task.CompletedTask;
        }

        public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
        {
            if (FailDeleteCollection)
            {
                throw new InvalidOperationException("Simulated vector store failure.");
            }

            DeletedCollectionNames.Add(collectionName);
            return Task.CompletedTask;
        }
    }

    private sealed class FaultInjectableRagCatalogStore(IRagCatalogStore inner) : IRagCatalogStore
    {
        public bool FailUpsertCollection { get; init; }

        public ValueTask<RagCollectionRecord?> GetCollectionAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.GetCollectionAsync(id, tenantId, cancellationToken);

        public ValueTask<IReadOnlyList<RagCollectionRecord>> ListCollectionsAsync(string tenantId, CancellationToken cancellationToken = default)
            => inner.ListCollectionsAsync(tenantId, cancellationToken);

        public ValueTask UpsertCollectionAsync(RagCollectionRecord collection, CancellationToken cancellationToken = default)
            => FailUpsertCollection
                ? throw new InvalidOperationException("Simulated catalog write failure.")
                : inner.UpsertCollectionAsync(collection, cancellationToken);

        public ValueTask<bool> DeleteCollectionAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.DeleteCollectionAsync(id, tenantId, cancellationToken);

        public ValueTask<RagDocumentRecord?> GetDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.GetDocumentAsync(id, tenantId, cancellationToken);

        public ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsAsync(Guid collectionId, string tenantId, CancellationToken cancellationToken = default)
            => inner.ListDocumentsAsync(collectionId, tenantId, cancellationToken);

        public ValueTask UpsertDocumentAsync(RagDocumentRecord document, CancellationToken cancellationToken = default)
            => inner.UpsertDocumentAsync(document, cancellationToken);

        public ValueTask<bool> DeleteDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => inner.DeleteDocumentAsync(id, tenantId, cancellationToken);
    }

    private sealed class CapturingEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata => new("test");

        public void Dispose() { }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(EmbeddingGeneratorMetadata) ? Metadata : null;
    }
}
