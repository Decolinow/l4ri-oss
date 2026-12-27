using Lari.AI.Runtime.Tests.Memory.Vector;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Runtime.Billing.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Application;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Tests.Retrieval.Domain;
using Microsoft.Extensions.AI;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

public sealed class VectorMemoryBackendTests
{
    [Fact]
    public async Task SaveAsync_UsesOneStableAnonymizedCollectionPerTenant()
    {
        var vectorStore = VectorStoreMocks.WithCollections();
        var ragService = new Mock<IRagService>();
        var ingestedCollections = new List<string>();
        var documents = new List<RagDocument>();
        ragService
            .Setup(service => service.IngestAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<RagDocument>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, IEnumerable<RagDocument>, CancellationToken>(
                (collection, batch, _) =>
                {
                    ingestedCollections.Add(collection);
                    documents.AddRange(batch);
                })
            .Returns(Task.CompletedTask);
        var backend = new VectorMemoryBackend(vectorStore.Object, ragService.Object, 1536);

        await backend.SaveAsync(Memory("tenant-a", "user-1", "session-1", "Prefers concise answers."), cancellationToken: TestContext.Current.CancellationToken);
        await backend.SaveAsync(Memory("tenant-a", "user-1", "session-2", "Uses .NET for backend services."), cancellationToken: TestContext.Current.CancellationToken);
        await backend.SaveAsync(Memory("tenant-a", "user-2", "session-3", "Prefers TypeScript."), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ingestedCollections[0], ingestedCollections[1]);
        Assert.Equal(ingestedCollections[0], ingestedCollections[2]);
        Assert.StartsWith("lari_memory_", ingestedCollections[0]);
        Assert.DoesNotContain("tenant-a", ingestedCollections[0]);
        Assert.DoesNotContain("user-1", ingestedCollections[0]);
        Assert.Equal("session-1", documents[0].Metadata![MemoryMetadataKeys.SessionId]);
        Assert.Equal("session-2", documents[1].Metadata![MemoryMetadataKeys.SessionId]);
        vectorStore.Verify(
            store => store.CreateCollectionAsync(
                ingestedCollections[0], 1536, VectorDistance.Cosine, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task SearchAsync_UsesTheScoreWithoutImportance_WhenTheServiceCanScoreThatWay()
    {
        var ragService = new Mock<IRagService>();
        var profiled = ragService.As<IRagProfiledSearch>();
        RagScoreProfile? seen = null;
        profiled
            .Setup(service => service.SearchAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IDictionary<string, object>?>(), It.IsAny<int>(),
                It.IsAny<RagScoreProfile>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, IDictionary<string, object>?, int, RagScoreProfile, CancellationToken>((_, _, _, _, profile, _) => seen = profile)
            .ReturnsAsync([]);
        var backend = new VectorMemoryBackend(VectorStoreMocks.WithCollections().Object, ragService.Object, 1536);

        await backend.SearchAsync("tenant-a", "user-1", "query", sessionId: null, limit: 5, TestContext.Current.CancellationToken);

        Assert.Equal(RagScoreProfile.SemanticOnly, seen);
        ragService.Verify(
            service => service.SearchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SearchAsync_CanRestrictResultsToCurrentSession()
    {
        var vectorStore = VectorStoreMocks.WithCollections();
        var ragService = new Mock<IRagService>();
        IDictionary<string, object>? capturedFilter = null;
        ragService
            .Setup(service => service.SearchAsync(
                It.IsAny<string>(),
                "coding preferences",
                It.IsAny<IDictionary<string, object>>(),
                4,
                It.IsAny<CancellationToken>()))
            .Callback<string, string, IDictionary<string, object>, int, CancellationToken>(
                (_, _, filter, _, _) => capturedFilter = filter)
            .ReturnsAsync(
            [
                new RagQueryResult(
                    "Use concise C# examples.",
                    0.91,
                    new Dictionary<string, object>
                    {
                        [MemoryMetadataKeys.MemoryId] = "memory-1",
                        [MemoryMetadataKeys.SessionId] = "session-1",
                        [MemoryMetadataKeys.Category] = "preference",
                        [MemoryMetadataKeys.Importance] = 4,
                        [MemoryMetadataKeys.Reason] = "Improves future answers",
                        [MemoryMetadataKeys.CreatedAt] = "2026-07-27T12:00:00Z"
                    })
            ]);
        var backend = new VectorMemoryBackend(vectorStore.Object, ragService.Object, 1536);

        var results = await backend.SearchAsync("tenant-a", "user-1", "coding preferences", "session-1", 4, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("session-1", capturedFilter![MemoryMetadataKeys.SessionId]);
        var result = Assert.Single(results);
        Assert.Equal("memory-1", result.Id);
        Assert.Equal("Use concise C# examples.", result.Content);
        Assert.Equal(4, result.Importance);
    }

    /// <summary>
    /// Regression test: memory
    /// previously always wrote to the single injected <see cref="IVectorStore"/>
    /// regardless of the tenant's active VectorStorage module.
    /// </summary>
    [Fact]
    public async Task SaveAsync_WithVectorStoreResolver_RoutesToResolvedTenantStore()
    {
        var defaultVectorStore = VectorStoreMocks.WithCollections();
        var defaultRagService = new Mock<IRagService>();
        var tenantVectorStore = VectorStoreMocks.WithCollections();
        var tenantRagService = new Mock<IRagService>();

        var backend = new VectorMemoryBackend(
            defaultVectorStore.Object,
            defaultRagService.Object,
            1536,
            vectorStoreResolver: new StubVectorStoreResolver(tenantVectorStore.Object),
            ragServiceFactory: new StubRagServiceFactory(tenantRagService.Object));

        await backend.SaveAsync(Memory("tenant-a", "user-1", "session-1", "Prefers concise answers."), cancellationToken: TestContext.Current.CancellationToken);

        defaultVectorStore.Verify(
            store => store.CreateCollectionAsync(
                It.IsAny<string>(), It.IsAny<int>(), It.IsAny<VectorDistance>(), It.IsAny<CancellationToken>()),
            Times.Never);
        tenantVectorStore.Verify(
            store => store.CreateCollectionAsync(
                It.IsAny<string>(), 1536, VectorDistance.Cosine, It.IsAny<CancellationToken>()),
            Times.Once);
        defaultRagService.Verify(
            service => service.IngestAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<RagDocument>>(), It.IsAny<CancellationToken>()),
            Times.Never);
        tenantRagService.Verify(
            service => service.IngestAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<RagDocument>>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_DeletesFromTheResolvedTenantStore()
    {
        var vectorStore = VectorStoreMocks.WithCollections();
        vectorStore
            .Setup(store => store.GetPointsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new VectorPoint("memory-1", new Dictionary<string, object> { [MemoryMetadataKeys.UserId] = "user-1" }, null)]);
        var backend = new VectorMemoryBackend(vectorStore.Object, new Mock<IRagService>().Object, 1536);
        var collectionName = VectorMemoryBackend.BuildCollectionName("tenant-a");

        var deleted = await backend.DeleteAsync("tenant-a", "user-1", "memory-1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(deleted);
        vectorStore.Verify(
            store => store.DeleteAsync(collectionName, "memory-1", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_ForAnUnknownMemory_ReturnsFalseAndDeletesNothing()
    {
        var vectorStore = VectorStoreMocks.WithCollections();
        vectorStore
            .Setup(store => store.GetPointsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        var backend = new VectorMemoryBackend(vectorStore.Object, new Mock<IRagService>().Object, 1536);

        var deleted = await backend.DeleteAsync("tenant-a", "user-1", "missing", cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(deleted);
        vectorStore.Verify(
            store => store.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// the memory path previously built its RAG
    /// service with the sync factory (dropping tenantId and the usage tracker),
    /// so memory save/search embeddings were never recorded. Tenant-aware
    /// factory creation must route embedding usage into the ledger.
    /// </summary>
    [Fact]
    public async Task SaveAsync_WithTenantAwareFactory_RecordsMemoryEmbeddingUsage()
    {
        var usageStore = new InMemoryEmbeddingUsageStore();
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(usageStore));
        var tenantVectorStore = VectorStoreMocks.WithCollections();
        var backend = CreateTenantAwareBackend(
            usageStore,
            tracker,
            tenantVectorStore);

        await backend.SaveAsync(
            Memory("tenant-a", "user-1", "session-1", "Prefers concise answers."),
            cancellationToken: TestContext.Current.CancellationToken);

        var record = Assert.Single(
            await usageStore.ListAsync("tenant-a", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(EmbeddingUsagePurpose.MemoryWrite, record.Purpose);
        Assert.Equal(5, record.Tokens);
        Assert.Equal("tenant-a", record.TenantId);
    }

    [Fact]
    public async Task SearchAsync_WithTenantAwareFactory_RecordsMemoryEmbeddingUsage()
    {
        var usageStore = new InMemoryEmbeddingUsageStore();
        var tracker = new DefaultEmbeddingUsageTracker(UsageLedgerWriter.Over(usageStore));
        var tenantVectorStore = VectorStoreMocks.WithCollections();
        tenantVectorStore
            .Setup(store => store.SearchAsync(
                It.IsAny<string>(),
                It.IsAny<VectorSearchParams>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<VectorSearchResult>());
        var backend = CreateTenantAwareBackend(
            usageStore,
            tracker,
            tenantVectorStore);

        await backend.SearchAsync(
            "tenant-a",
            "user-1",
            "coding preferences",
            sessionId: null,
            limit: 4,
            cancellationToken: TestContext.Current.CancellationToken);

        var record = Assert.Single(
            await usageStore.ListAsync("tenant-a", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(EmbeddingUsagePurpose.MemorySearch, record.Purpose);
        Assert.Equal(5, record.Tokens);
    }

    private static VectorMemoryBackend CreateTenantAwareBackend(
        InMemoryEmbeddingUsageStore usageStore,
        DefaultEmbeddingUsageTracker tracker,
        Mock<IVectorStore> tenantVectorStore)
    {
        var factory = new DefaultRagServiceFactory(
            new StubEmbeddingGenerator(),
            usageTracker: tracker);
        var backend = new VectorMemoryBackend(
            VectorStoreMocks.WithCollections().Object,
            new Mock<IRagService>().Object,
            // The length of the vectors StubEmbeddingGenerator returns: a store of another length is refused.
            2,
            vectorStoreResolver: new StubVectorStoreResolver(tenantVectorStore.Object),
            ragServiceFactory: factory);
        return backend;
    }

    private sealed class StubEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public EmbeddingGeneratorMetadata Metadata => new("stub");

        public void Dispose() { }

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values,
            EmbeddingGenerationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var inputs = values.ToArray();
            return Task.FromResult(
                new GeneratedEmbeddings<Embedding<float>>(
                    inputs.Select(_ =>
                        new Embedding<float>(new float[] { 1f, 0f })
                        {
                            ModelId = "stub/embedding"
                        })
                    .ToList())
                {
                    Usage = new UsageDetails
                    {
                        InputTokenCount = inputs.Length * 5,
                        TotalTokenCount = inputs.Length * 5
                    }
                });
        }

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(EmbeddingGeneratorMetadata) ? Metadata : null;
    }

    private static UserMemory Memory(string tenantId, string userId, string sessionId, string content)
        => new(
            Guid.CreateVersion7().ToString(),
            content,
            tenantId,
            userId,
            sessionId,
            Guid.CreateVersion7().ToString(),
            "preference",
            4,
            "Useful in future conversations",
            DateTimeOffset.UtcNow);
}
