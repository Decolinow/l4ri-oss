using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Tests.Memory.Domain;
using Microsoft.Extensions.Logging;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// R5.2: the collection create/update
/// flow persists the optional <see cref="HybridSearchConfig"/> and
/// <see cref="RagCollectionRecord.QueryLogEnabled"/> settings, keeps existing
/// values when the optional fields are omitted on update, and rejects invalid
/// hybrid-search configurations.
/// </summary>
public sealed class RagManagementCollectionConfigTests
{
    private sealed class SpyKeywordBackend(bool durable) : IKeywordRetrievalBackend
    {
        public bool IsDurable => durable;
        public int SearchCount { get; private set; }

        public Task IndexAsync(string collectionName, string chunkId, string content, IDictionary<string, object>? metadata = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query, int limit, CancellationToken cancellationToken = default)
        {
            SearchCount++;
            return Task.FromResult<IReadOnlyList<RankedResult>>([]);
        }
    }

    [Fact]
    public async Task CreateCollectionAsync_WithHybridSearchAndQueryLogDisabled_PersistsConfig()
    {
        var service = CreateService();
        var hybrid = new HybridSearchConfig
        {
            KeywordEnabled = true,
            MaxResults = 8,
            RrfK = 30,
            WeightVector = 0.6,
            WeightKeyword = 0.3,
            WeightGraph = 0.1
        };

        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand(
                "Docs",
                null,
                2,
                HybridSearch: hybrid,
                QueryLogEnabled: false),
            TestContext.Current.CancellationToken);

        Assert.Equal(hybrid, collection.HybridConfig);
        Assert.False(collection.QueryLogEnabled);
    }

    [Fact]
    public async Task CreateCollectionAsync_WithoutOptionalFields_UsesDefaults()
    {
        var service = CreateService();

        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand("Docs", null, 2),
            TestContext.Current.CancellationToken);

        Assert.Null(collection.HybridConfig);
        Assert.True(collection.QueryLogEnabled);
    }

    [Fact]
    public async Task UpdateCollectionAsync_OmittingOptionalFields_KeepsExistingConfig()
    {
        var service = CreateService();
        var hybrid = new HybridSearchConfig { KeywordEnabled = true, MaxResults = 8 };
        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand(
                "Docs",
                null,
                2,
                HybridSearch: hybrid,
                QueryLogEnabled: false),
            TestContext.Current.CancellationToken);

        var updated = await service.UpdateCollectionAsync(
            collection.Id,
            "acme",
            new SaveRagCollectionCommand("Docs", "Renamed"),
            TestContext.Current.CancellationToken);

        Assert.NotNull(updated);
        Assert.Equal(hybrid, updated.HybridConfig);
        Assert.False(updated.QueryLogEnabled);
    }

    [Fact]
    public async Task UpdateCollectionAsync_OverridingOptionalFields_ReplacesConfig()
    {
        var service = CreateService();
        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand(
                "Docs",
                null,
                2,
                HybridSearch: new HybridSearchConfig { KeywordEnabled = true },
                QueryLogEnabled: false),
            TestContext.Current.CancellationToken);
        var replacement = new HybridSearchConfig
        {
            KeywordEnabled = true,
            RerankerEnabled = true,
            RerankerKind = RerankerKind.Heuristic
        };

        var updated = await service.UpdateCollectionAsync(
            collection.Id,
            "acme",
            new SaveRagCollectionCommand(
                "Docs",
                null,
                HybridSearch: replacement,
                QueryLogEnabled: true),
            TestContext.Current.CancellationToken);

        Assert.NotNull(updated);
        Assert.Equal(replacement, updated.HybridConfig);
        Assert.True(updated.QueryLogEnabled);
    }

    [Fact]
    public async Task CreateCollectionAsync_InvalidHybridSearch_Throws()
    {
        var service = CreateService();

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.CreateCollectionAsync(
                "acme",
                new SaveRagCollectionCommand(
                    "Docs",
                    null,
                    2,
                    HybridSearch: new HybridSearchConfig { MaxResults = 0 }),
                TestContext.Current.CancellationToken));

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.CreateCollectionAsync(
                "acme",
                new SaveRagCollectionCommand(
                    "Docs",
                    null,
                    2,
                    HybridSearch: new HybridSearchConfig { RrfK = 0 }),
                TestContext.Current.CancellationToken));

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.CreateCollectionAsync(
                "acme",
                new SaveRagCollectionCommand(
                    "Docs",
                    null,
                    2,
                    HybridSearch: new HybridSearchConfig { WeightVector = -1 }),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpdateCollectionAsync_InvalidHybridSearch_Throws()
    {
        var service = CreateService();
        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand("Docs", null, 2),
            TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.UpdateCollectionAsync(
                collection.Id,
                "acme",
                new SaveRagCollectionCommand(
                    "Docs",
                    null,
                    HybridSearch: new HybridSearchConfig { MaxResults = 0 }),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateCollection_WithKeywordEnabledOnAProcessLocalBackend_IsRefused()
    {
        var service = CreateService(keywordBackend: new InMemoryKeywordRetrievalBackend());

        var exception = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.CreateCollectionAsync(
                "acme",
                new SaveRagCollectionCommand("Docs", null, 2, HybridSearch: new HybridSearchConfig { KeywordEnabled = true }),
                TestContext.Current.CancellationToken));

        Assert.Contains("durable", exception.Message);
    }

    [Fact]
    public async Task UpdateCollection_WithKeywordEnabledOnAProcessLocalBackend_IsRefused()
    {
        var service = CreateService(keywordBackend: new InMemoryKeywordRetrievalBackend());
        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand("Docs", null, 2),
            TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.UpdateCollectionAsync(
                collection.Id,
                "acme",
                new SaveRagCollectionCommand("Docs", null, HybridSearch: new HybridSearchConfig { KeywordEnabled = true }),
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateCollection_WithKeywordEnabledOnAProcessLocalBackend_IsAllowedWhenTheHostOptsIn()
    {
        var service = CreateService(keywordBackend: new InMemoryKeywordRetrievalBackend(), allowProcessLocalKeywordIndex: true);

        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand("Docs", null, 2, HybridSearch: new HybridSearchConfig { KeywordEnabled = true }),
            TestContext.Current.CancellationToken);

        Assert.True(collection.HybridConfig!.KeywordEnabled);
    }

    [Fact]
    public async Task CreateCollection_WithKeywordEnabledOnADurableBackend_IsAllowed()
    {
        var service = CreateService(keywordBackend: new SpyKeywordBackend(durable: true));

        var collection = await service.CreateCollectionAsync(
            "acme",
            new SaveRagCollectionCommand("Docs", null, 2, HybridSearch: new HybridSearchConfig { KeywordEnabled = true }),
            TestContext.Current.CancellationToken);

        Assert.True(collection.HybridConfig!.KeywordEnabled);
    }

    [Fact]
    public async Task Search_ExistingCollectionOnAProcessLocalBackend_SkipsKeywordAndWarns()
    {
        var catalog = new InMemoryRagCatalogStore();
        var keyword = new SpyKeywordBackend(durable: false);
        var logger = new CapturingLogger<DefaultRagManagementService>();
        var service = CreateService(catalog, keyword, logger: logger);
        var collection = ExistingKeywordCollection("acme");
        await catalog.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);

        await service.SearchAsync(collection.Id, "acme", "refund policy", cancellationToken: TestContext.Current.CancellationToken);
        await service.SearchAsync(collection.Id, "acme", "refund policy", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(0, keyword.SearchCount);
        Assert.Single(logger.Warnings, warning => warning.Contains("process-local", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Search_ExistingCollectionOnAProcessLocalBackend_StillUsesKeywordWhenTheHostOptsIn()
    {
        var catalog = new InMemoryRagCatalogStore();
        var keyword = new SpyKeywordBackend(durable: false);
        var service = CreateService(catalog, keyword, allowProcessLocalKeywordIndex: true);
        var collection = ExistingKeywordCollection("acme");
        await catalog.UpsertCollectionAsync(collection, TestContext.Current.CancellationToken);

        await service.SearchAsync(collection.Id, "acme", "refund policy", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, keyword.SearchCount);
    }

    private static RagCollectionRecord ExistingKeywordCollection(string tenantId) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        Name = "Docs",
        VectorStoreName = "docs-store",
        EmbeddingDimensions = 2,
        HybridConfig = new HybridSearchConfig { KeywordEnabled = true },
    };

    private static DefaultRagManagementService CreateService(
        InMemoryRagCatalogStore? catalog = null,
        IKeywordRetrievalBackend? keywordBackend = null,
        bool allowProcessLocalKeywordIndex = false,
        ILogger<DefaultRagManagementService>? logger = null)
    {
        var vectors = new TestVectorStore();
        return new DefaultRagManagementService(
            catalog ?? new InMemoryRagCatalogStore(),
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new StubChunker([new TextChunk("c", 4)]),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 100,
            logger: logger,
            graphDocumentStore: new FakeGraphDocumentStore(),
            keywordBackend: keywordBackend,
            hybridComponentFactory: keywordBackend is null ? null : new HybridRetrievalComponentFactory(),
            allowProcessLocalKeywordIndex: allowProcessLocalKeywordIndex);
    }
}
