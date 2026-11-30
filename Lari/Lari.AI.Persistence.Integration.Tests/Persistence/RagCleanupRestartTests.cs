using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.MongoDB.Rag;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// A cleanup task written through one store instance is drained by the reconciler pass of a new service over a new
/// store instance on the same database (a host restart), against real MongoDB.
/// </summary>
public sealed class RagCleanupRestartTests
{
    [Fact]
    public async Task MongoTask_EnqueuedBeforeARestart_IsDrainedByTheNextService()
    {
        var database = await IntegrationInfrastructure.TryCreateMongoDatabaseAsync(
            IntegrationInfrastructure.UniqueDatabaseName("lari_it_rag_cleanup_restart"));
        if (database is null)
        {
            Assert.Skip($"MongoDB at {IntegrationInfrastructure.MongoEndpointForDiagnostics} is not reachable.");
        }

        try
        {
            var first = new MongoRagCleanupStore(database);
            if (!await IntegrationInfrastructure.TryRunMongoMigrationAsync(
                    () => first.MigrateAsync(TestContext.Current.CancellationToken)))
            {
                Assert.Skip("MongoDB became unavailable during migration.");
            }

            await DrainAfterRestartAsync(first, new MongoRagCleanupStore(database));
        }
        finally
        {
            await IntegrationInfrastructure.TryDropMongoDatabaseAsync(database, TestContext.Current.CancellationToken);
        }
    }

    private static async Task DrainAfterRestartAsync(IRagCleanupStore before, IRagCleanupStore after)
    {
        var ct = TestContext.Current.CancellationToken;
        var tenant = $"tenant-{Guid.NewGuid():N}";
        var task = new RagCleanupTask
        {
            Id = Guid.NewGuid(),
            TenantId = tenant,
            Kind = RagCleanupTaskKind.CollectionDelete,
            CollectionId = Guid.NewGuid(),
            VectorStoreName = $"lari-restart-{Guid.NewGuid():N}",
            DocumentChunks = [new RagCleanupDocument(Guid.NewGuid(), ["chunk-1"])]
        };
        await before.EnqueueAsync(task, ct);

        var vectors = new RecordingVectorStore();
        var service = new DefaultRagManagementService(
            new InMemoryRagCatalogStore(),
            vectors,
            new DefaultRagService(vectors, new ConstantEmbeddingGenerator()),
            new NoChunker(),
            defaultEmbeddingDimensions: 2,
            cleanupStore: after);

        var completed = await service.ReconcileDeletionsAsync(tenant, ct);

        Assert.Equal(1, completed);
        Assert.Equal([task.VectorStoreName], vectors.DeletedCollectionNames);
        Assert.Empty(await after.ListAsync(tenant, 10, ct));
    }

    private sealed class NoChunker : ITextChunker
    {
        public Task<IEnumerable<TextChunk>> ChunkAsync(
            string text,
            int maxTokensPerChunk,
            int overlapTokens = 0,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<TextChunk>>([]);
    }

    private sealed class RecordingVectorStore : IVectorStore
    {
        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public List<string> DeletedCollectionNames { get; } = [];

        public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VectorSearchResult>>([]);

        public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task CreateCollectionAsync(string collectionName, int dimensions, VectorDistance distance = VectorDistance.Cosine, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default)
        {
            DeletedCollectionNames.Add(collectionName);
            return Task.CompletedTask;
        }
    }

    private sealed class ConstantEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata => new("test");

        public void Dispose()
        {
        }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList()));

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
    }
}
