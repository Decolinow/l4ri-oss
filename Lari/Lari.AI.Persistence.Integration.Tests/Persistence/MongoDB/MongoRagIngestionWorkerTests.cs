using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.MongoDB.Rag;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Ingestion recovery against a real MongoDB catalog: two recovery workers (two management services, as two replicas) over the same
/// collection claim a stuck document with the atomic <c>FindOneAndUpdate</c>, so it is indexed once.
/// </summary>
public sealed class MongoRagIngestionWorkerTests : IAsyncLifetime
{
    private const string Tenant = "tenant-mongo-worker";
    private IMongoDatabase? _database;

    public async ValueTask InitializeAsync()
    {
        _database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_rag_worker"));
        if (_database is not null
            && !await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                () => new MongoRagCatalogStore(_database).MigrateAsync(CancellationToken.None)))
        {
            _database = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null)
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(_database);
        }
    }

    [Fact]
    public async Task TwoWorkersOverTheMongoCatalog_IndexAStuckDocumentOnceAndASecondPassFindsNothing()
    {
        Assert.SkipWhen(_database is null, "MongoDB is not available.");
        var ct = TestContext.Current.CancellationToken;
        var catalog = new MongoRagCatalogStore(_database!);
        var now = DateTimeOffset.UtcNow;
        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = Tenant,
            Name = "Docs",
            Description = string.Empty,
            VectorStoreName = "lari-docs-worker",
            EmbeddingDimensions = 2,
            IsEnabled = true,
            CreatedAt = now,
            UpdatedAt = now
        };
        await catalog.UpsertCollectionAsync(collection, ct);
        var stuck = new RagDocumentRecord(
            Guid.CreateVersion7(), Tenant, collection.Id, "Doc", string.Empty, [], 3, "doc.txt", "text/plain", "content",
            RagDocumentStatus.Processing, [], null, now.AddMinutes(-10), now.AddMinutes(-10))
        {
            // A crashed replica's claim, long expired.
            ClaimedBy = "crashed-replica",
            ClaimExpiresAt = now.AddMinutes(-5)
        };
        await catalog.UpsertDocumentAsync(stuck, ct);

        var vectors = new CountingVectorStore();
        var tenants = new InMemoryTenantStore();
        await tenants.CreateAsync(new Tenant(Tenant, Tenant, TenantStatus.Active, false, now, now), ct);
        var workerA = Worker(catalog, vectors, tenants);
        var workerB = Worker(catalog, vectors, tenants);

        var results = await Task.WhenAll(workerA.RunPassAsync(ct), workerB.RunPassAsync(ct));

        Assert.Equal(1, results.Sum());
        var stored = (await catalog.GetDocumentAsync(stuck.Id, Tenant, ct))!;
        Assert.Equal(RagDocumentStatus.Ready, stored.Status);
        Assert.Null(stored.ClaimedBy);
        Assert.Equal(3, stored.ChunkIds.Count);
        Assert.Equal(3, vectors.UpsertedRecords);
        Assert.Equal(0, await workerA.RunPassAsync(ct));
    }

    private static RagIngestionWorker Worker(IRagCatalogStore catalog, IVectorStore vectors, InMemoryTenantStore tenants)
        => new(
            new DefaultRagManagementService(
                catalog,
                vectors,
                new DefaultRagService(vectors, new FixedEmbeddingGenerator()),
                new ThreeChunkChunker(),
                defaultEmbeddingDimensions: 2),
            tenants,
            NullLogger<RagIngestionWorker>.Instance);

    private sealed class ThreeChunkChunker : ITextChunker
    {
        public Task<IEnumerable<TextChunk>> ChunkAsync(
            string text,
            int maxTokensPerChunk,
            int overlapTokens = 0,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<TextChunk>>(
                Enumerable.Range(0, 3).Select(index => new TextChunk($"chunk {index} of {text}", 4)).ToList());
    }

    private sealed class FixedEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata => new("fixed");

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class CountingVectorStore : IVectorStore
    {
        // The ingestion runner checks the dimensions of the collection and reads back the points it wrote.
        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VectorPoint>>(ids.Where(_stored.ContainsKey).Select(id => new VectorPoint(id, new Dictionary<string, object>())).ToArray());

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => Task.FromResult<VectorCollectionInfo?>(new VectorCollectionInfo(0, 0, 0, 2, VectorDistance.Cosine, "green"));

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _stored = new();
        private int _upserted;

        public int UpsertedRecords => Volatile.Read(ref _upserted);

        public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
        {
            foreach (var record in records)
            {
                _stored[record.Id] = true;
                Interlocked.Increment(ref _upserted);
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
            => Task.CompletedTask;

        public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
