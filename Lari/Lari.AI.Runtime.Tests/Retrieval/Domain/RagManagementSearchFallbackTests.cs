using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Tests.Memory.Domain;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// A disabled vector source is never queried, in any search branch (the vector-only fallbacks included),
/// and HyDE expansion is skipped when the vector source it feeds is off.
/// </summary>
[Collection(Lari.AI.Runtime.Tests.Agents.Execution.Domain.RuntimeTelemetryCollection.Name)]
public sealed class RagManagementSearchFallbackTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class SpyKeywordBackend(bool durable) : IKeywordRetrievalBackend
    {
        public bool IsDurable => durable;

        public Task IndexAsync(string collectionName, string chunkId, string content, IDictionary<string, object>? metadata = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RankedResult>>([]);
    }

    public enum FallbackCondition
    {
        NoComponentFactory,
        KeywordEnabledWithoutBackend,
        KeywordEnabledOnProcessLocalBackend,
        GraphEnabledWithoutBackend,
        NoKeywordNorGraphSource
    }

    private static HybridSearchConfig Config(FallbackCondition condition, bool vectorEnabled) => condition switch
    {
        FallbackCondition.GraphEnabledWithoutBackend => new HybridSearchConfig { VectorEnabled = vectorEnabled, GraphEnabled = true },
        FallbackCondition.NoKeywordNorGraphSource => new HybridSearchConfig { VectorEnabled = vectorEnabled },
        _ => new HybridSearchConfig { VectorEnabled = vectorEnabled, KeywordEnabled = true }
    };

    private static (IKeywordRetrievalBackend? Keyword, IHybridRetrievalComponentFactory? Factory) Backends(FallbackCondition condition)
        => condition switch
        {
            FallbackCondition.NoComponentFactory => (new SpyKeywordBackend(durable: true), null),
            FallbackCondition.KeywordEnabledOnProcessLocalBackend => (new SpyKeywordBackend(durable: false), new HybridRetrievalComponentFactory()),
            _ => (null, null)
        };

    [Theory]
    [InlineData(FallbackCondition.NoComponentFactory)]
    [InlineData(FallbackCondition.KeywordEnabledWithoutBackend)]
    [InlineData(FallbackCondition.KeywordEnabledOnProcessLocalBackend)]
    [InlineData(FallbackCondition.GraphEnabledWithoutBackend)]
    [InlineData(FallbackCondition.NoKeywordNorGraphSource)]
    public async Task Search_WhenTheVectorSourceIsDisabled_NeverQueriesTheVectorStore(FallbackCondition condition)
    {
        var (keyword, factory) = Backends(condition);
        var fixture = await Fixture.CreateAsync("tenant-a", Config(condition, vectorEnabled: false), keyword, factory);

        var results = await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "access review", cancellationToken: Ct);

        Assert.Empty(results);
        Assert.Equal(0, fixture.Vectors.SearchCount);
    }

    [Theory]
    [InlineData(FallbackCondition.NoComponentFactory)]
    [InlineData(FallbackCondition.KeywordEnabledWithoutBackend)]
    [InlineData(FallbackCondition.KeywordEnabledOnProcessLocalBackend)]
    [InlineData(FallbackCondition.GraphEnabledWithoutBackend)]
    [InlineData(FallbackCondition.NoKeywordNorGraphSource)]
    public async Task Search_WhenTheVectorSourceIsEnabled_KeepsReturningVectorResultsInEveryFallback(FallbackCondition condition)
    {
        var (keyword, factory) = Backends(condition);
        var fixture = await Fixture.CreateAsync("tenant-a", Config(condition, vectorEnabled: true), keyword, factory);

        var results = await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "access review", cancellationToken: Ct);

        Assert.NotEmpty(results);
        Assert.Equal(1, fixture.Vectors.SearchCount);
    }

    [Fact]
    public async Task Search_WithEverySourceDisabled_ReturnsEmptyAndWarnsOncePerCollection()
    {
        var logger = new CapturingLogger<DefaultRagManagementService>();
        var config = new HybridSearchConfig { VectorEnabled = false };
        var fixture = await Fixture.CreateAsync("tenant-a", config, logger: logger);

        await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "one", cancellationToken: Ct);
        await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "two", cancellationToken: Ct);

        Assert.Equal(0, fixture.Vectors.SearchCount);
        Assert.Single(logger.Warnings, warning => warning.Contains("no enabled search source is usable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Search_WhenTheVectorSourceIsDisabled_DoesNotCallTheQueryExpander()
    {
        var expander = new FixedQueryExpander("expanded");
        var config = new HybridSearchConfig { VectorEnabled = false, HyDEEnabled = true, HyDECount = 1 };
        var fixture = await Fixture.CreateAsync("tenant-a", config, expander: expander);

        await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "access review", cancellationToken: Ct);

        Assert.Equal(0, expander.CallCount);
    }

    [Fact]
    public async Task Search_WhenTheVectorSourceIsEnabled_StillCallsTheQueryExpander()
    {
        var expander = new FixedQueryExpander("expanded");
        var config = new HybridSearchConfig { HyDEEnabled = true, HyDECount = 1 };
        var fixture = await Fixture.CreateAsync("tenant-a", config, expander: expander);

        await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "access review", cancellationToken: Ct);

        Assert.Equal(1, expander.CallCount);
    }

    [Fact]
    public async Task Search_ADisabledSourceOfOneTenantDoesNotChangeAnotherTenantsVectorSearch()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore { SearchResults = [VectorResult(Guid.NewGuid())] };
        var disabled = await Fixture.CreateAsync(
            "tenant-a", new HybridSearchConfig { VectorEnabled = false }, catalog: catalog, vectors: vectors);
        var enabled = await Fixture.CreateAsync(
            "tenant-b", new HybridSearchConfig(), catalog: catalog, vectors: vectors);

        var emptyResults = await disabled.Service.SearchAsync(disabled.Collection.Id, "tenant-a", "q", cancellationToken: Ct);
        var results = await enabled.Service.SearchAsync(enabled.Collection.Id, "tenant-b", "q", cancellationToken: Ct);

        Assert.Empty(emptyResults);
        Assert.NotEmpty(results);
        Assert.Equal(1, vectors.SearchCount);
    }

    private sealed class GateRecorder(bool blocked) : Lari.AI.Core.Billing.Ports.IModelCallUsageRecorder
    {
        public List<Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose> Asked { get; } = [];

        public ValueTask<IAsyncDisposable> BeginCallAsync(
            Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose purpose, long estimatedTokens, CancellationToken cancellationToken = default)
        {
            Asked.Add(purpose);
            return blocked
                ? throw new Lari.AI.Core.Billing.Domain.SupportingCallBlockedException(purpose, "budget used up")
                : ValueTask.FromResult<IAsyncDisposable>(Lari.AI.Core.Billing.Ports.IModelCallUsageRecorder.NoHold.Instance);
        }

        public ValueTask RecordAsync(
            Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose purpose, string? provider, string? model,
            Microsoft.Extensions.AI.UsageDetails? usage, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Search_WithAUsedUpBudget_SkipsTheQueryEmbeddingAndNeverQueriesTheVectorStore()
    {
        var gate = new GateRecorder(blocked: true);
        var fixture = await Fixture.CreateAsync("tenant-a", new HybridSearchConfig(), usageRecorder: gate);

        var results = await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "access review", cancellationToken: Ct);

        Assert.Empty(results);
        Assert.Equal(0, fixture.Vectors.SearchCount);
        Assert.Equal([Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose.RagSearch], gate.Asked);
    }

    [Fact]
    public async Task Search_WithRoomInTheBudget_HoldsTheQueryEmbeddingAndSearches()
    {
        var gate = new GateRecorder(blocked: false);
        var fixture = await Fixture.CreateAsync("tenant-a", new HybridSearchConfig(), usageRecorder: gate);

        var results = await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "access review", cancellationToken: Ct);

        Assert.NotEmpty(results);
        Assert.Equal([Lari.AI.Core.Billing.Domain.EmbeddingUsagePurpose.RagSearch], gate.Asked);
    }

    // --- lari.rag.query.duration and lari.rag.query.results, labelled by the retrieval mode that ran ---

    private static readonly string[] RagInstruments = ["lari.rag.query.duration", "lari.rag.query.results"];
    private static readonly string[] RagModes = ["vector", "text", "hybrid", "graph", "fusion"];

    [Fact]
    public async Task ARagSearch_RecordsItsDurationAndResultCount_ByMode()
    {
        using var recorder = new Lari.AI.Runtime.Tests.Observability.MetricRecorder(RagInstruments);
        var fixture = await Fixture.CreateAsync("tenant-a", new HybridSearchConfig());

        var results = await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "access review", cancellationToken: Ct);

        var duration = Assert.Single(recorder.Of("lari.rag.query.duration"));
        Assert.Equal("vector", duration.Tags["mode"]);
        Assert.True(duration.Value >= 0);
        var count = Assert.Single(recorder.Of("lari.rag.query.results"));
        Assert.Equal("vector", count.Tags["mode"]);
        Assert.Equal(results.Count, count.Value);
    }

    [Fact]
    public async Task AVectorAndKeywordSearch_IsHybrid_AndAKeywordOnlySearchIsText()
    {
        using var recorder = new Lari.AI.Runtime.Tests.Observability.MetricRecorder(RagInstruments);
        var hybrid = await Fixture.CreateAsync(
            "tenant-a", new HybridSearchConfig { KeywordEnabled = true }, new SpyKeywordBackend(durable: true), new HybridRetrievalComponentFactory());
        var textOnly = await Fixture.CreateAsync(
            "tenant-b", new HybridSearchConfig { VectorEnabled = false, KeywordEnabled = true }, new SpyKeywordBackend(durable: true), new HybridRetrievalComponentFactory());

        await hybrid.Service.SearchAsync(hybrid.Collection.Id, "tenant-a", "access review", cancellationToken: Ct);
        await textOnly.Service.SearchAsync(textOnly.Collection.Id, "tenant-b", "access review", cancellationToken: Ct);

        Assert.Equal(["hybrid", "text"], recorder.Of("lari.rag.query.duration").Select(m => m.Tags["mode"]).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(0, textOnly.Vectors.SearchCount);
    }

    [Fact]
    public async Task ASearchWithNoUsableSource_IsNotCountedAsAQuery()
    {
        using var recorder = new Lari.AI.Runtime.Tests.Observability.MetricRecorder(RagInstruments);
        var fixture = await Fixture.CreateAsync("tenant-a", new HybridSearchConfig { VectorEnabled = false });

        await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "access review", cancellationToken: Ct);

        Assert.Empty(recorder.Of("lari.rag.query.duration"));
        Assert.Empty(recorder.Of("lari.rag.query.results"));
    }

    [Theory]
    [InlineData(new[] { "vector" }, "vector")]
    [InlineData(new[] { "keyword" }, "text")]
    [InlineData(new[] { "graph" }, "graph")]
    [InlineData(new[] { "vector", "keyword" }, "hybrid")]
    [InlineData(new[] { "vector", "graph" }, "fusion")]
    [InlineData(new[] { "keyword", "graph" }, "fusion")]
    [InlineData(new[] { "vector", "keyword", "graph" }, "fusion")]
    public void TheModeLabel_IsDerivedFromTheSourcesThatRan_AndStaysInTheFixedVocabulary(string[] sources, string expected)
    {
        var mode = DefaultRagManagementService.RagModeOf(sources);

        Assert.Equal(expected, mode);
        Assert.Contains(mode, RagModes);
    }

    [Fact]
    public async Task EveryRagMeasurement_CarriesOnlyTheModeLabel()
    {
        using var recorder = new Lari.AI.Runtime.Tests.Observability.MetricRecorder(RagInstruments);
        var fixture = await Fixture.CreateAsync("tenant-a", new HybridSearchConfig());

        await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "one", cancellationToken: Ct);
        await fixture.Service.SearchAsync(fixture.Collection.Id, "tenant-a", "two", cancellationToken: Ct);

        recorder.AssertWithinVocabulary("lari.rag.query.duration", "mode", RagModes);
        recorder.AssertWithinVocabulary("lari.rag.query.results", "mode", RagModes);
        Assert.Equal(2, recorder.Of("lari.rag.query.duration").Count);
    }

    [Fact]
    public async Task CreateCollectionAsync_WithEverySourceDisabled_IsRefused()
    {
        var service = Fixture.NewService(new InMemoryRagCatalogStore(), new TestVectorStore(), null, null, null, null);

        var exception = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.CreateCollectionAsync(
                "acme",
                new SaveRagCollectionCommand("Docs", null, 2, HybridSearch: new HybridSearchConfig { VectorEnabled = false }),
                Ct));

        Assert.Contains("Enable at least one search source", exception.Message);
    }

    [Fact]
    public async Task UpdateCollectionAsync_WithEverySourceDisabled_IsRefused()
    {
        var service = Fixture.NewService(new InMemoryRagCatalogStore(), new TestVectorStore(), null, null, null, null);
        var collection = await service.CreateCollectionAsync("acme", new SaveRagCollectionCommand("Docs", null, 2), Ct);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.UpdateCollectionAsync(
                collection.Id,
                "acme",
                new SaveRagCollectionCommand("Docs", null, HybridSearch: new HybridSearchConfig { VectorEnabled = false }),
                Ct));
    }

    private static VectorSearchResult VectorResult(Guid documentId) => new(
        Guid.CreateVersion7().ToString(),
        0.91,
        new Dictionary<string, object>
        {
            [RagMetadataKeys.Content] = "Privileged access must be reviewed every quarter.",
            [RagMetadataKeys.DocumentId] = documentId.ToString(),
            [RagMetadataKeys.ChunkIndex] = 3
        });

    private sealed class Fixture
    {
        public required DefaultRagManagementService Service { get; init; }
        public required TestVectorStore Vectors { get; init; }
        public required RagCollectionRecord Collection { get; init; }

        public static DefaultRagManagementService NewService(
            InMemoryRagCatalogStore catalog,
            TestVectorStore vectors,
            IKeywordRetrievalBackend? keyword,
            IHybridRetrievalComponentFactory? factory,
            IQueryExpander? expander,
            ILogger<DefaultRagManagementService>? logger,
            Lari.AI.Core.Billing.Ports.IModelCallUsageRecorder? usageRecorder = null)
            => new(
                catalog,
                vectors,
                new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
                new StubChunker([new TextChunk("c", 4)]),
                defaultEmbeddingDimensions: 2,
                maxTokensPerChunk: 100,
                logger: logger,
                graphDocumentStore: new FakeGraphDocumentStore(),
                keywordBackend: keyword,
                hybridComponentFactory: factory,
                queryExpander: expander,
                usageRecorder: usageRecorder);

        public static async Task<Fixture> CreateAsync(
            string tenantId,
            HybridSearchConfig config,
            IKeywordRetrievalBackend? keyword = null,
            IHybridRetrievalComponentFactory? factory = null,
            IQueryExpander? expander = null,
            ILogger<DefaultRagManagementService>? logger = null,
            InMemoryRagCatalogStore? catalog = null,
            TestVectorStore? vectors = null,
            Lari.AI.Core.Billing.Ports.IModelCallUsageRecorder? usageRecorder = null)
        {
            catalog ??= new InMemoryRagCatalogStore();
            var now = DateTimeOffset.UtcNow;
            var collection = new RagCollectionRecord
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                Name = "Docs",
                Description = string.Empty,
                VectorStoreName = $"docs-{tenantId}",
                EmbeddingDimensions = 2,
                IsEnabled = true,
                HybridConfig = config,
                CreatedAt = now,
                UpdatedAt = now
            };
            var document = new RagDocumentRecord(
                Guid.CreateVersion7(),
                tenantId,
                collection.Id,
                "Doc",
                string.Empty,
                [],
                3,
                "doc.txt",
                "text/plain",
                "content",
                RagDocumentStatus.Ready,
                [Guid.CreateVersion7().ToString()],
                null,
                now,
                now);
            await catalog.UpsertCollectionAsync(collection, cancellationToken: Ct);
            await catalog.UpsertDocumentAsync(document, cancellationToken: Ct);
            vectors ??= new TestVectorStore { SearchResults = [VectorResult(document.Id)] };
            return new Fixture
            {
                Service = NewService(catalog, vectors, keyword, factory, expander, logger, usageRecorder),
                Vectors = vectors,
                Collection = collection
            };
        }
    }
}
