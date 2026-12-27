using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Documents.Chunking;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// Durable cleanup tasks for collection create, delete and the reconciler pass. Every backend fails and then
/// recovers; a crash is a task that was left behind.
/// </summary>
public sealed class RagCleanupTaskTests
{
    private const string Tenant = "tenant-a";

    [Fact]
    public async Task Delete_WhenTheVectorStoreFails_KeepsADeleteTaskAndTheNextPassRemovesIt()
    {
        var harness = new Harness();
        var collection = await harness.CreateCollectionAsync();
        harness.Vectors.FailDeleteCollection = true;

        Assert.True(await harness.Service.DeleteCollectionAsync(collection.Id, Tenant, Ct));

        Assert.Null(await harness.Catalog.GetCollectionAsync(collection.Id, Tenant, Ct));
        var task = Assert.Single(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
        Assert.Equal(RagCleanupTaskKind.CollectionDelete, task.Kind);
        Assert.Equal(1, task.Attempts);
        Assert.NotNull(task.LastError);
        Assert.Empty(harness.Vectors.DeletedCollectionNames);

        harness.Vectors.FailDeleteCollection = false;
        var completed = await harness.Service.ReconcileDeletionsAsync(Tenant, Ct);

        Assert.Equal(1, completed);
        Assert.Equal([collection.VectorStoreName], harness.Vectors.DeletedCollectionNames);
        Assert.Empty(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
    }

    [Fact]
    public async Task Delete_WhenEverythingSucceeds_LeavesNoTask()
    {
        var harness = new Harness();
        var collection = await harness.CreateCollectionAsync();

        Assert.True(await harness.Service.DeleteCollectionAsync(collection.Id, Tenant, Ct));

        Assert.Empty(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
        Assert.Equal([collection.VectorStoreName], harness.Vectors.DeletedCollectionNames);
    }

    [Fact]
    public async Task Delete_WhenKeywordCleanupFails_KeepsTheTaskAndTheNextPassRemovesTheEntries()
    {
        var harness = new Harness();
        var collection = await harness.CreateCollectionAsync();
        var document = await harness.SeedDocumentAsync(collection, "chunk-1", "chunk-2");
        harness.Keyword.FailingChunkId = "chunk-2";

        Assert.True(await harness.Service.DeleteCollectionAsync(collection.Id, Tenant, Ct));

        var task = Assert.Single(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
        Assert.Equal(document.Id, Assert.Single(task.DocumentChunks).DocumentId);
        Assert.Equal(["chunk-1", "chunk-2"], Assert.Single(task.DocumentChunks).ChunkIds);

        harness.Keyword.FailingChunkId = null;
        await harness.Service.ReconcileDeletionsAsync(Tenant, Ct);

        Assert.Contains("chunk-2", harness.Keyword.Deleted);
        Assert.Empty(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
    }

    [Fact]
    public async Task Delete_WhenGraphCleanupFails_KeepsTheTaskAndTheNextPassRemovesTheDocument()
    {
        var harness = new Harness();
        var collection = await harness.CreateCollectionAsync();
        var document = await harness.SeedDocumentAsync(collection, "chunk-1");
        harness.Graph.FailDelete = true;

        Assert.True(await harness.Service.DeleteCollectionAsync(collection.Id, Tenant, Ct));
        Assert.Single(await harness.Cleanup.ListAsync(Tenant, 10, Ct));

        harness.Graph.FailDelete = false;
        await harness.Service.ReconcileDeletionsAsync(Tenant, Ct);

        Assert.Equal([(Tenant, document.Id)], harness.Graph.Deleted);
        Assert.Empty(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
    }

    [Fact]
    public async Task Create_WhenTheCatalogWriteAndTheCompensationFail_KeepsAProvisionTaskThatTheNextPassCompletes()
    {
        var harness = new Harness();
        harness.Catalog.FailUpsertCollection = true;
        harness.Vectors.FailDeleteCollection = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.CreateCollectionAsync());

        var orphan = Assert.Single(harness.Vectors.CreatedCollectionNames);
        var task = Assert.Single(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
        Assert.Equal(RagCleanupTaskKind.CollectionProvision, task.Kind);
        Assert.Equal(orphan, task.VectorStoreName);
        Assert.Equal(1, task.Attempts);

        harness.Catalog.FailUpsertCollection = false;
        harness.Vectors.FailDeleteCollection = false;
        var completed = await harness.Service.ReconcileDeletionsAsync(Tenant, Ct);

        Assert.Equal(1, completed);
        Assert.Equal([orphan], harness.Vectors.DeletedCollectionNames);
        Assert.Empty(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
    }

    [Fact]
    public async Task Create_WhenTheCompensationSucceeds_LeavesNoTask()
    {
        var harness = new Harness();
        harness.Catalog.FailUpsertCollection = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.CreateCollectionAsync());

        Assert.Single(harness.Vectors.DeletedCollectionNames);
        Assert.Empty(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
    }

    [Fact]
    public async Task Create_WhenTheVectorStoreFailsToCreate_KeepsAFailedProvisionTask()
    {
        var harness = new Harness();
        harness.Vectors.FailCreateCollection = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.CreateCollectionAsync());

        var task = Assert.Single(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
        Assert.Equal(RagCleanupTaskKind.CollectionProvision, task.Kind);
        Assert.Equal(1, task.Attempts);
    }

    [Fact]
    public async Task Create_WhenItSucceeds_LeavesNoTask()
    {
        var harness = new Harness();

        await harness.CreateCollectionAsync();

        Assert.Empty(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
    }

    [Fact]
    public async Task Create_WhenTheProcessStopsBeforeTheCatalogWrite_TheNextPassDeletesTheVectorCollection()
    {
        var harness = new Harness();
        var vectorStoreName = "lari-orphan";
        await harness.Cleanup.EnqueueAsync(Provision(vectorStoreName, DateTimeOffset.UtcNow.AddHours(-1)), Ct);

        await harness.Service.ReconcileDeletionsAsync(Tenant, Ct);

        Assert.Equal([vectorStoreName], harness.Vectors.DeletedCollectionNames);
        Assert.Empty(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
    }

    [Fact]
    public async Task Create_WhenTheProcessStopsAfterTheCatalogWrite_TheNextPassCompletesWithoutDeleting()
    {
        var harness = new Harness();
        var collection = await harness.CreateCollectionAsync();
        await harness.Cleanup.EnqueueAsync(
            Provision(collection.VectorStoreName, DateTimeOffset.UtcNow.AddHours(-1)) with { Id = collection.Id, CollectionId = collection.Id },
            Ct);

        var completed = await harness.Service.ReconcileDeletionsAsync(Tenant, Ct);

        Assert.Equal(1, completed);
        Assert.Empty(harness.Vectors.DeletedCollectionNames);
        Assert.NotNull(await harness.Catalog.GetCollectionAsync(collection.Id, Tenant, Ct));
        Assert.Empty(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
    }

    [Fact]
    public async Task Provision_TaskOfAnInFlightCreate_IsLeftAloneUntilTheGracePeriodPasses()
    {
        var harness = new Harness();
        await harness.Cleanup.EnqueueAsync(Provision("lari-in-flight", DateTimeOffset.UtcNow), Ct);

        var completed = await harness.Service.ReconcileDeletionsAsync(Tenant, Ct);

        Assert.Equal(0, completed);
        Assert.Empty(harness.Vectors.DeletedCollectionNames);
        var task = Assert.Single(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
        Assert.Equal(0, task.Attempts);
    }

    [Fact]
    public async Task Reconcile_NeverProcessesAnotherTenantsTasks()
    {
        var harness = new Harness();
        await harness.Cleanup.EnqueueAsync(Provision("lari-a", DateTimeOffset.UtcNow.AddHours(-1)), Ct);

        var completed = await harness.Service.ReconcileDeletionsAsync("tenant-b", Ct);

        Assert.Equal(0, completed);
        Assert.Empty(harness.Vectors.DeletedCollectionNames);
        Assert.Single(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
    }

    [Fact]
    public async Task Reconcile_RetriesAFailingTaskOnEveryPassUpToTheLimitThenLogsAnErrorAndKeepsIt()
    {
        var logger = new CapturingLogger();
        var harness = new Harness(logger);
        var collection = await harness.CreateCollectionAsync();
        harness.Vectors.FailDeleteCollection = true;
        await harness.Service.DeleteCollectionAsync(collection.Id, Tenant, Ct);

        for (var pass = 0; pass < DefaultRagManagementService.MaxCleanupAttempts + 5; pass++)
        {
            await harness.Service.ReconcileDeletionsAsync(Tenant, Ct);
        }

        var task = Assert.Single(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
        Assert.Equal(DefaultRagManagementService.MaxCleanupAttempts, task.Attempts);
        Assert.Equal(DefaultRagManagementService.MaxCleanupAttempts, harness.Vectors.DeleteCollectionCalls);
        Assert.Contains(logger.Errors, message => message.Contains(task.Id.ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reconcile_ProcessesAtMostFiftyTasksPerPassOldestFirst()
    {
        var harness = new Harness();
        for (var index = 0; index < 55; index++)
        {
            await harness.Cleanup.EnqueueAsync(
                Provision($"lari-{index}", DateTimeOffset.UtcNow.AddHours(-2).AddSeconds(index)),
                Ct);
        }

        var completed = await harness.Service.ReconcileDeletionsAsync(Tenant, Ct);

        Assert.Equal(50, completed);
        Assert.Equal(5, (await harness.Cleanup.ListAsync(Tenant, 100, Ct)).Count);
        Assert.Equal(Enumerable.Range(0, 50).Select(index => $"lari-{index}"), harness.Vectors.DeletedCollectionNames);
    }

    [Fact]
    public async Task WithoutACleanupStore_CreateAndDeleteBehaveAsBefore()
    {
        var vectors = new FlakyVectorStore { FailDeleteCollection = true };
        var catalog = new InMemoryRagCatalogStore();
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new MarkdownAwareChunker(),
            defaultEmbeddingDimensions: 2);
        var collection = await service.CreateCollectionAsync(
            Tenant, new SaveRagCollectionCommand("Docs", null, 2), Ct);

        Assert.True(await service.DeleteCollectionAsync(collection.Id, Tenant, Ct));
        Assert.Equal(0, await service.ReconcileDeletionsAsync(Tenant, Ct));
        Assert.Null(await catalog.GetCollectionAsync(collection.Id, Tenant, Ct));
    }

    [Fact]
    public async Task DeleteOfAnUnknownCollection_LeavesNoTask()
    {
        var harness = new Harness();

        Assert.False(await harness.Service.DeleteCollectionAsync(Guid.NewGuid(), Tenant, Ct));

        Assert.Empty(await harness.Cleanup.ListAsync(Tenant, 10, Ct));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RagCleanupTask Provision(string vectorStoreName, DateTimeOffset createdAt)
        => new()
        {
            Id = Guid.NewGuid(),
            TenantId = Tenant,
            Kind = RagCleanupTaskKind.CollectionProvision,
            CollectionId = Guid.NewGuid(),
            VectorStoreName = vectorStoreName,
            CreatedAt = createdAt,
            UpdatedAt = createdAt
        };

    private sealed class Harness
    {
        public Harness(ILogger<DefaultRagManagementService>? logger = null)
        {
            Catalog = new ToggleCatalog(new InMemoryRagCatalogStore());
            Vectors = new FlakyVectorStore();
            Cleanup = new InMemoryRagCleanupStore();
            Keyword = new FlakyKeywordBackend();
            Graph = new FlakyGraphStore();
            Service = new DefaultRagManagementService(
                Catalog,
                Vectors,
                new DefaultRagService(Vectors, new CapturingEmbeddingGenerator()),
                new MarkdownAwareChunker(),
                defaultEmbeddingDimensions: 2,
                logger: logger,
                graphDocumentStore: Graph,
                keywordBackend: Keyword,
                cleanupStore: Cleanup);
        }

        public ToggleCatalog Catalog { get; }
        public FlakyVectorStore Vectors { get; }
        public InMemoryRagCleanupStore Cleanup { get; }
        public FlakyKeywordBackend Keyword { get; }
        public FlakyGraphStore Graph { get; }
        public DefaultRagManagementService Service { get; }

        public async Task<RagCollectionRecord> CreateCollectionAsync()
            => await Service.CreateCollectionAsync(Tenant, new SaveRagCollectionCommand("Docs", null, 2), Ct);

        public async Task<RagDocumentRecord> SeedDocumentAsync(RagCollectionRecord collection, params string[] chunkIds)
        {
            var now = DateTimeOffset.UtcNow;
            var document = new RagDocumentRecord(
                Guid.CreateVersion7(), collection.TenantId, collection.Id, "Doc", string.Empty, [], 3,
                "doc.txt", "text/plain", "content", RagDocumentStatus.Ready, chunkIds, null, now, now);
            await Catalog.UpsertDocumentAsync(document, Ct);
            return document;
        }
    }

    private sealed class FlakyVectorStore : IVectorStore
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
        public int DeleteCollectionCalls { get; private set; }
        public bool FailDeleteCollection { get; set; }
        public bool FailCreateCollection { get; set; }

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
            => Task.CompletedTask;

        public Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
        {
            if (FailCreateCollection)
            {
                throw new InvalidOperationException("Simulated vector store failure.");
            }

            CreatedCollectionNames.Add(collectionName);
            return Task.CompletedTask;
        }

        public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
        {
            DeleteCollectionCalls++;
            if (FailDeleteCollection)
            {
                throw new InvalidOperationException("Simulated vector store failure.");
            }

            DeletedCollectionNames.Add(collectionName);
            return Task.CompletedTask;
        }
    }

    private sealed class FlakyKeywordBackend : IKeywordRetrievalBackend
    {
        public string? FailingChunkId { get; set; }
        public List<string> Deleted { get; } = [];

        public Task IndexAsync(string collectionName, string chunkId, string content, IDictionary<string, object>? metadata = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
        {
            if (chunkId == FailingChunkId)
            {
                throw new InvalidOperationException("Simulated keyword backend failure.");
            }

            Deleted.Add(chunkId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RankedResult>>([]);
    }

    private sealed class FlakyGraphStore : IGraphDocumentStore
    {
        public bool FailDelete { get; set; }
        public List<(string TenantId, Guid DocumentId)> Deleted { get; } = [];

        public Lari.AI.Core.Modules.Domain.ModuleCategory? RequiredCategory => null;

        public Task IndexDocumentAsync(GraphDocument document, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken cancellationToken = default)
        {
            if (FailDelete)
            {
                throw new InvalidOperationException("Simulated graph store failure.");
            }

            Deleted.Add((tenantId, documentId));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<GraphChunk>> SearchAsync(string tenantId, string query, int limit = 10, Guid? collectionId = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GraphChunk>>([]);

        public Task<IReadOnlyList<GraphEntity>> GetChunkEntitiesAsync(string tenantId, string chunkId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GraphEntity>>([]);
    }

    private sealed class ToggleCatalog(IRagCatalogStore inner) : IRagCatalogStore
    {
        public bool FailUpsertCollection { get; set; }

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

    private sealed class CapturingLogger : ILogger<DefaultRagManagementService>
    {
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                Errors.Add(formatter(state, exception));
            }
        }
    }
}
