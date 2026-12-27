using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Fusion;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Fusion;

/// <summary>The opt-in graph + vector fusion — ranking, fallback, latency budget and tenant isolation.</summary>
public sealed class GraphVectorFusionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RankedResult R(string id, double score, string source = "x", string? tenant = null) =>
        new(id, $"content {id}", score, source, tenant is null ? null : new Dictionary<string, object> { ["tenant"] = tenant });

    private static IReadOnlyDictionary<string, IReadOnlyList<RankedResult>> Sources(
        IReadOnlyList<RankedResult>? vector = null, IReadOnlyList<RankedResult>? graph = null)
    {
        var map = new Dictionary<string, IReadOnlyList<RankedResult>>();
        if (vector is not null) map["vector"] = vector;
        if (graph is not null) map["graph"] = graph;
        return map;
    }

    [Fact]
    public void ScoresAreNormalizedPerSource_SoGraphHitCountsAndCosineScoresAreComparable()
    {
        var fusion = new GraphVectorFusion(0.5, 0.5);
        // Graph "scores" are entity-hit counts (1..9); vector scores are cosine similarities.
        var fused = fusion.Fuse(Sources(
            vector: [R("a", 0.90), R("b", 0.50)],
            graph: [R("b", 9), R("c", 1)]), 10);

        // a: vector 1.0*0.5 = 0.5; b: 0 + 0.5 + bonus 0.1 = 0.6; c: 0.
        Assert.Equal(["b", "a", "c"], fused.Select(r => r.Id));
        Assert.Equal(0.6, fused[0].Score, 6);
        Assert.Equal(0.5, fused[1].Score, 6);
        Assert.All(fused, r => Assert.Equal("GraphVectorFusion", r.Strategy));
    }

    [Fact]
    public void ACandidateFoundByBothSourcesOutranksANearTieFoundByOne()
    {
        var fusion = new GraphVectorFusion(0.5, 0.5);
        var fused = fusion.Fuse(Sources(
            vector: [R("only-vector", 0.80), R("both", 0.78), R("floor", 0.10)],
            graph: [R("both", 5), R("floor-graph", 1)]), 10);

        Assert.Equal("both", fused[0].Id);
    }

    [Fact]
    public void WeightsDecideWhichSourceLeads()
    {
        var sources = Sources(vector: [R("v", 1.0), R("z", 0.0)], graph: [R("g", 1.0), R("y", 0.0)]);
        Assert.Equal("v", new GraphVectorFusion(0.9, 0.1).Fuse(sources, 5)[0].Id);
        Assert.Equal("g", new GraphVectorFusion(0.1, 0.9).Fuse(sources, 5)[0].Id);
    }

    [Fact]
    public void WhenGraphReturnsNothingTheVectorOrderIsPreservedWithFullScale()
    {
        var fused = new GraphVectorFusion(0.5, 0.5).Fuse(
            Sources(vector: [R("a", 0.9), R("b", 0.7), R("c", 0.2)], graph: []), 10);

        Assert.Equal(["a", "b", "c"], fused.Select(r => r.Id));
        Assert.Equal(1.0, fused[0].Score, 6); // not halved by the missing graph weight
    }

    [Fact]
    public void WhenVectorReturnsNothingTheGraphDecidesAlone_AndEmptyInputsGiveNothing()
    {
        var fusion = new GraphVectorFusion(0.5, 0.5);
        Assert.Equal(["g1", "g2"], fusion.Fuse(Sources(graph: [R("g1", 4), R("g2", 2)]), 10).Select(r => r.Id));
        Assert.Empty(fusion.Fuse(Sources(), 10));
        Assert.Empty(fusion.Fuse(Sources(vector: [], graph: []), 10));
    }

    [Fact]
    public void TiesAreBrokenDeterministicallyAndTopKIsRespected()
    {
        var fusion = new GraphVectorFusion(0.5, 0.5);
        var flat = Sources(vector: [R("m", 0.5), R("a", 0.5), R("z", 0.5)]);
        var first = fusion.Fuse(flat, 2);
        Assert.Equal(["m", "a"], first.Select(r => r.Id)); // equal scores keep the vector rank order
        Assert.Equal(first.Select(r => r.Id), fusion.Fuse(flat, 2).Select(r => r.Id));
        Assert.Empty(fusion.Fuse(flat, 0));
    }

    [Fact]
    public void InvalidWeightsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => new GraphVectorFusion(0, 0));
        Assert.Throws<ArgumentException>(() => new GraphVectorFusion(-1, 1));
    }

    [Fact]
    public void FactoryBuildsTheStrategyOnlyWhenSelected_AndDefaultStaysReciprocalRankFusion()
    {
        var factory = new HybridRetrievalComponentFactory();
        Assert.IsType<GraphVectorFusion>(factory.CreateFusion(new HybridSearchConfig { FusionType = FusionStrategyKind.GraphVector }));
        Assert.IsType<ReciprocalRankFusion>(factory.CreateFusion(HybridSearchConfig.CreateDefault()));
        Assert.False(HybridSearchConfig.CreateDefault().GraphEnabled);
    }

    private sealed class TenantAwareGraph(Func<string, string, int, CancellationToken, Task<IReadOnlyList<RankedResult>>> search) : IGraphRetrievalBackend
    {
        public List<string> Tenants { get; } = [];
        public List<Guid?> Collections { get; } = [];

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string tenantId, string query, int limit, Guid? collectionId = null, CancellationToken cancellationToken = default)
        {
            Tenants.Add(tenantId);
            Collections.Add(collectionId);
            return search(tenantId, query, limit, cancellationToken);
        }
    }

    [Fact]
    public async Task GraphSource_PassesTheTenantAndNeverReturnsAnotherTenantsCandidates()
    {
        var graph = new TenantAwareGraph((tenant, _, _, _) =>
            Task.FromResult<IReadOnlyList<RankedResult>>([R($"{tenant}-chunk", 1)]));

        var a = await GraphCandidateSource.SearchAsync(graph, "tenant-a", "q", 5, TimeSpan.FromSeconds(1), null, null, NullLogger.Instance, Ct);
        var b = await GraphCandidateSource.SearchAsync(graph, "tenant-b", "q", 5, TimeSpan.FromSeconds(1), null, null, NullLogger.Instance, Ct);

        Assert.Equal(["tenant-a-chunk"], a.Select(r => r.Id));
        Assert.Equal(["tenant-b-chunk"], b.Select(r => r.Id));
        Assert.Equal(["tenant-a", "tenant-b"], graph.Tenants);
        Assert.Empty(await GraphCandidateSource.SearchAsync(graph, " ", "q", 5, TimeSpan.FromSeconds(1), null, null, NullLogger.Instance, Ct));
        Assert.Equal(2, graph.Tenants.Count); // a blank tenant never reaches the backend
    }

    [Fact]
    public async Task GraphSource_TimeoutAndFailureFallBackToEmpty_ButCallerCancellationPropagates()
    {
        var slow = new TenantAwareGraph(async (_, _, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return [];
        });
        var broken = new TenantAwareGraph((_, _, _, _) => throw new InvalidOperationException("neo4j down"));

        Assert.Empty(await GraphCandidateSource.SearchAsync(slow, "t", "q", 5, TimeSpan.FromMilliseconds(50), null, null, NullLogger.Instance, Ct));
        Assert.Empty(await GraphCandidateSource.SearchAsync(broken, "t", "q", 5, TimeSpan.FromSeconds(1), null, null, NullLogger.Instance, Ct));

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await GraphCandidateSource.SearchAsync(slow, "t", "q", 5, TimeSpan.FromSeconds(5), null, null, NullLogger.Instance, cancelled.Token));
    }

    [Fact]
    public async Task GraphSource_NarrowsToTheRequestedDocument()
    {
        var graph = new TenantAwareGraph((_, _, _, _) => Task.FromResult<IReadOnlyList<RankedResult>>(
        [
            new("d1-0", "x", 1, "graph", new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "d1" }),
            new("d2-0", "y", 1, "graph", new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "d2" }),
            new("nometa", "z", 1, "graph")
        ]));

        var results = await GraphCandidateSource.SearchAsync(graph, "t", "q", 5, TimeSpan.FromSeconds(1), "d1", null, NullLogger.Instance, Ct);
        Assert.Equal(["d1-0"], results.Select(r => r.Id));
    }

    // ---- service-backed: the whole search path with a tenant-aware catalog, vector store and graph backend ----

    [Fact]
    public async Task Service_FusesGraphAndVectorCandidatesForOneTenantAndIsolatesTheOther()
    {
        var collectionA = NewCollection("tenant-a", GraphVectorConfig());
        var collectionB = NewCollection("tenant-b", GraphVectorConfig());
        var catalog = new TenantCatalog(collectionA, collectionB);
        var graph = new TenantAwareGraph((tenant, _, _, _) => Task.FromResult<IReadOnlyList<RankedResult>>(tenant == "tenant-a"
            ? [Chunk("docA-1", 3, "A graph-only chunk"), Chunk("docA-0", 2, "A shared chunk")]
            : [Chunk("docB-0", 3, "B secret chunk")]));
        var service = NewService(catalog, new TenantVector(), graph);

        var forA = await service.SearchAsync(collectionA.Id, "tenant-a", "azure pricing", 5, cancellationToken: Ct);
        var forB = await service.SearchAsync(collectionB.Id, "tenant-b", "azure pricing", 5, cancellationToken: Ct);

        Assert.Equal(["tenant-a", "tenant-b"], graph.Tenants);
        Assert.Contains(forA, r => r.Content == "A graph-only chunk");
        Assert.DoesNotContain(forA, r => r.Content.Contains("B secret", StringComparison.Ordinal));
        Assert.DoesNotContain(forB, r => r.Content.Contains("A ", StringComparison.Ordinal) && r.Content.StartsWith('A'));
        Assert.Contains(forB, r => r.Content == "B secret chunk");
        // The shared chunk is found by vector and graph, so it leads the ranking for tenant A.
        Assert.Equal("A shared chunk", forA[0].Content);
    }

    [Fact]
    public async Task Service_PassesTheCollectionIdToTheGraphBackend()
    {
        var collection = NewCollection("tenant-a", GraphVectorConfig());
        var graph = new TenantAwareGraph((_, _, _, _) => Task.FromResult<IReadOnlyList<RankedResult>>([]));
        var service = NewService(new TenantCatalog(collection), new TenantVector(), graph);

        await service.SearchAsync(collection.Id, "tenant-a", "azure", 5, cancellationToken: Ct);

        Assert.Equal([collection.Id], graph.Collections);
    }

    [Fact]
    public async Task Service_WithTheDefaultFusion_AlsoPassesTheCollectionIdToTheGraphBackend()
    {
        var config = new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, MaxResults = 10 };
        var collection = NewCollection("tenant-a", config);
        var graph = new TenantAwareGraph((_, _, _, _) => Task.FromResult<IReadOnlyList<RankedResult>>([]));
        var service = NewService(new TenantCatalog(collection), new TenantVector(), graph);

        await service.SearchAsync(collection.Id, "tenant-a", "azure", 5, cancellationToken: Ct);

        Assert.Equal([collection.Id], graph.Collections);
    }

    [Fact]
    public async Task Service_WhenTheGraphBackendFailsTheSearchStillReturnsVectorResults()
    {
        var collection = NewCollection("tenant-a", GraphVectorConfig());
        var graph = new TenantAwareGraph((_, _, _, _) => throw new InvalidOperationException("graph down"));
        var service = NewService(new TenantCatalog(collection), new TenantVector(), graph);

        var results = await service.SearchAsync(collection.Id, "tenant-a", "azure", 5, cancellationToken: Ct);

        Assert.Equal(["A shared chunk"], results.Select(r => r.Content));
    }

    [Fact]
    public async Task Service_IsOffByDefault_TheDefaultConfigNeverCallsTheGraphBackend()
    {
        var collection = NewCollection("tenant-a", new HybridSearchConfig { VectorEnabled = true, GraphEnabled = false, MaxResults = 10 });
        var graph = new TenantAwareGraph((_, _, _, _) => Task.FromResult<IReadOnlyList<RankedResult>>([Chunk("x-0", 1, "graph")]));
        var service = NewService(new TenantCatalog(collection), new TenantVector(), graph);

        await service.SearchAsync(collection.Id, "tenant-a", "azure", 5, cancellationToken: Ct);

        Assert.Empty(graph.Tenants);
    }

    [Fact]
    public async Task Service_AChunkFoundByVectorAndKeywordAppearsOnceWithAHigherScore()
    {
        var collection = NewCollection("tenant-a", new HybridSearchConfig { VectorEnabled = true, KeywordEnabled = true, MaxResults = 10 });
        var vector = new FixedVector(
            VectorResult("content d1", 0.9, "d1", 0),
            VectorResult("content d2", 0.8, "d2", 0));
        var keyword = new FixedKeyword(
            new RankedResult(
                Guid.NewGuid().ToString(),
                "content d2",
                5,
                "keyword",
                new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "d2", [RagMetadataKeys.ChunkIndex] = 0 }));
        var service = NewService(new TenantCatalog(collection), vector, null, keyword);

        var results = await service.SearchAsync(collection.Id, "tenant-a", "azure", 5, cancellationToken: Ct);

        Assert.Equal(2, results.Count);
        Assert.Equal("content d2", results[0].Content);
        Assert.True(results[0].Score > results[1].Score);
    }

    [Fact]
    public async Task Service_KeywordResultWithoutMetadataKeepsItsId()
    {
        var collection = NewCollection("tenant-a", new HybridSearchConfig { VectorEnabled = true, KeywordEnabled = true, MaxResults = 10 });
        var vector = new FixedVector(VectorResult("content d1", 0.9, "d1", 0));
        var keyword = new FixedKeyword(new RankedResult("kw-1", "keyword only", 5, "keyword"));
        var service = NewService(new TenantCatalog(collection), vector, null, keyword);

        var results = await service.SearchAsync(collection.Id, "tenant-a", "azure", 5, cancellationToken: Ct);

        Assert.Contains(results, r => r.Content == "keyword only");
        Assert.Contains(results, r => r.Content == "content d1");
    }

    [Fact]
    public async Task Service_WhenTheKeywordBackendFails_ReturnsVectorResults()
    {
        var collection = NewCollection("tenant-a", new HybridSearchConfig { VectorEnabled = true, KeywordEnabled = true, MaxResults = 10 });
        var vector = new FixedVector(VectorResult("content d1", 0.9, "d1", 0));
        var service = NewService(new TenantCatalog(collection), vector, null, new FixedKeyword(new InvalidOperationException("neo4j down")));

        var results = await service.SearchAsync(collection.Id, "tenant-a", "azure", 5, cancellationToken: Ct);

        Assert.Equal(["content d1"], results.Select(r => r.Content));
    }

    [Fact]
    public async Task Service_WhenTheCallerCancelsDuringKeywordSearch_Propagates()
    {
        var collection = NewCollection("tenant-a", new HybridSearchConfig { VectorEnabled = true, KeywordEnabled = true, MaxResults = 10 });
        var vector = new FixedVector(VectorResult("content d1", 0.9, "d1", 0));
        using var cts = new CancellationTokenSource();
        var keyword = new FixedKeyword(new OperationCanceledException(cts.Token), () => cts.Cancel());
        var service = NewService(new TenantCatalog(collection), vector, null, keyword);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.SearchAsync(collection.Id, "tenant-a", "azure", 5, cancellationToken: cts.Token).AsTask());
    }

    [Fact]
    public async Task Service_DocumentSearch_AsksTheKeywordBackendForThatDocument()
    {
        var collection = NewCollection("tenant-a", new HybridSearchConfig { VectorEnabled = true, KeywordEnabled = true, MaxResults = 10 });
        var document = await SeedDocumentAsync(collection);
        var keyword = new FixedKeyword();
        var service = NewService(document.Catalog, new FixedVector(), null, keyword);

        await service.SearchDocumentAsync(document.Record.Id, "tenant-a", "azure", 5, cancellationToken: Ct);

        Assert.Equal([document.Record.Id.ToString()], keyword.DocumentIds);
    }

    [Fact]
    public async Task GraphSource_WithADocumentFilter_AsksForMoreCandidates()
    {
        var limits = new List<int>();
        var graph = new TenantAwareGraph((_, _, limit, _) =>
        {
            limits.Add(limit);
            return Task.FromResult<IReadOnlyList<RankedResult>>([]);
        });
        var plain = NewCollection("tenant-a", new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, MaxResults = 10 });
        var fused = NewCollection("tenant-a", GraphVectorConfig());
        var plainDocument = await SeedDocumentAsync(plain);
        var fusedDocument = await SeedDocumentAsync(fused);

        await NewService(plainDocument.Catalog, new FixedVector(), graph).SearchDocumentAsync(plainDocument.Record.Id, "tenant-a", "azure", 5, cancellationToken: Ct);
        await NewService(fusedDocument.Catalog, new FixedVector(), graph).SearchDocumentAsync(fusedDocument.Record.Id, "tenant-a", "azure", 5, cancellationToken: Ct);
        await NewService(new TenantCatalog(plain), new FixedVector(), graph).SearchAsync(plain.Id, "tenant-a", "azure", 5, cancellationToken: Ct);

        // The graph is asked for the candidate pool (max(4 x 5, 20) = 20), and under a document filter for min(pool * 10, 200).
        Assert.Equal([200, 200, 20], limits);
    }

    private static async Task<(InMemoryRagCatalogStore Catalog, RagDocumentRecord Record)> SeedDocumentAsync(RagCollectionRecord collection)
    {
        var catalog = new InMemoryRagCatalogStore();
        await catalog.UpsertCollectionAsync(collection, Ct);
        var now = DateTimeOffset.UtcNow;
        var record = new RagDocumentRecord(
            Guid.NewGuid(), collection.TenantId, collection.Id, "Doc", string.Empty, [], 3, "doc.txt", "text/plain", "content",
            RagDocumentStatus.Ready, [], null, now, now);
        await catalog.UpsertDocumentAsync(record, Ct);
        return (catalog, record);
    }

    private static RagQueryResult VectorResult(string content, double score, string documentId, int chunkIndex) =>
        new(content, score, new Dictionary<string, object>
        {
            [RagMetadataKeys.DocumentId] = documentId,
            [RagMetadataKeys.ChunkIndex] = chunkIndex
        });

    private sealed class FixedVector(params RagQueryResult[] results) : IRagService
    {
        public Task IngestAsync(string collectionName, IEnumerable<RagDocument> documents, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<RagQueryResult>> SearchAsync(string collectionName, string query, int limit = 5, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RagQueryResult>>(results);

        public Task<IReadOnlyList<RagQueryResult>> SearchAsync(string collectionName, string query, IDictionary<string, object> filter, int limit = 5, CancellationToken cancellationToken = default)
            => SearchAsync(collectionName, query, limit, cancellationToken);
    }

    private sealed class FixedKeyword : IKeywordRetrievalBackend
    {
        private readonly RankedResult[] _results;
        private readonly Exception? _throwOnSearch;
        private readonly Action? _onSearch;

        public FixedKeyword(params RankedResult[] results) => _results = results;

        public FixedKeyword(Exception? throwOnSearch, Action? onSearch = null)
        {
            _results = [];
            _throwOnSearch = throwOnSearch;
            _onSearch = onSearch;
        }

        public List<string?> DocumentIds { get; } = [];

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query, int limit, string? documentId, CancellationToken cancellationToken = default)
        {
            DocumentIds.Add(documentId);
            return SearchAsync(collectionName, query, limit, cancellationToken);
        }

        public Task IndexAsync(string collectionName, string chunkId, string content, IDictionary<string, object>? metadata = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query, int limit, CancellationToken cancellationToken = default)
        {
            _onSearch?.Invoke();
            return _throwOnSearch is not null
                ? throw _throwOnSearch
                : Task.FromResult<IReadOnlyList<RankedResult>>(_results);
        }
    }

    private static HybridSearchConfig GraphVectorConfig() => new()
    {
        VectorEnabled = true,
        GraphEnabled = true,
        FusionType = FusionStrategyKind.GraphVector,
        MaxResults = 10,
        GraphTimeoutMilliseconds = 1000
    };

    private static RagCollectionRecord NewCollection(string tenant, HybridSearchConfig config) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenant,
        Name = $"col-{tenant}",
        VectorStoreName = $"store-{tenant}",
        IsEnabled = true,
        HybridConfig = config,
        QueryLogEnabled = false
    };

    private static RankedResult Chunk(string id, double score, string content) =>
        new(id, content, score, "graph", new Dictionary<string, object>
        {
            [RagMetadataKeys.DocumentId] = id.Split('-')[0],
            [RagMetadataKeys.ChunkIndex] = id.Split('-')[1]
        });

    private static DefaultRagManagementService NewService(
        IRagCatalogStore catalog,
        IRagService rag,
        IGraphRetrievalBackend? graph,
        IKeywordRetrievalBackend? keyword = null) =>
        new(catalog,
            new NullVectorStore(),
            rag,
            new FixedChunker(),
            graphBackend: graph,
            keywordBackend: keyword,
            hybridComponentFactory: new HybridRetrievalComponentFactory(),
            logger: NullLogger<DefaultRagManagementService>.Instance);

    private sealed class TenantCatalog(params RagCollectionRecord[] collections) : IRagCatalogStore
    {
        public ValueTask UpsertCollectionAsync(RagCollectionRecord collection, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<RagCollectionRecord?> GetCollectionAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(collections.FirstOrDefault(c => c.Id == id && c.TenantId == tenantId));

        public ValueTask<IReadOnlyList<RagCollectionRecord>> ListCollectionsAsync(string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<RagCollectionRecord>>(collections.Where(c => c.TenantId == tenantId).ToArray());

        public ValueTask<bool> DeleteCollectionAsync(Guid id, string tenantId, CancellationToken cancellationToken = default) => ValueTask.FromResult(true);

        public ValueTask UpsertDocumentAsync(RagDocumentRecord document, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<RagDocumentRecord?> GetDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<RagDocumentRecord?>(null);

        public ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsAsync(Guid collectionId, string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<RagDocumentRecord>>([]);

        public ValueTask<bool> DeleteDocumentAsync(Guid id, string tenantId, CancellationToken cancellationToken = default) => ValueTask.FromResult(true);
    }

    /// <summary>Vector search returns the same shared chunk for tenant A's store and a different one for tenant B's.</summary>
    private sealed class TenantVector : IRagService
    {
        public Task IngestAsync(string collectionName, IEnumerable<RagDocument> documents, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<RagQueryResult>> SearchAsync(string collectionName, string query, int limit = 5, CancellationToken cancellationToken = default)
        {
            var isA = collectionName.EndsWith("tenant-a", StringComparison.Ordinal);
            IReadOnlyList<RagQueryResult> results = isA
                ? [new("A shared chunk", 0.9, new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "docA", [RagMetadataKeys.ChunkIndex] = 0 })]
                : [new("B vector chunk", 0.8, new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = "docB", [RagMetadataKeys.ChunkIndex] = 1 })];
            return Task.FromResult(results);
        }

        public Task<IReadOnlyList<RagQueryResult>> SearchAsync(string collectionName, string query, IDictionary<string, object> filter, int limit = 5, CancellationToken cancellationToken = default)
            => SearchAsync(collectionName, query, limit, cancellationToken);
    }

    private sealed class NullVectorStore : IVectorStore
    {
        public Task<IReadOnlyList<VectorPoint>> GetPointsAsync(string collectionName, IReadOnlyList<string> ids, bool includeVectors, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<VectorCollectionInfo?> GetCollectionInfoAsync(string collectionName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task CreateCollectionAsync(string collectionName, int embeddingDimensions, VectorDistance distanceMetric = VectorDistance.Cosine, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteByFilterAsync(string collectionName, IDictionary<string, object> filter, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteCollectionAsync(string collectionName, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpsertAsync(string collectionName, IEnumerable<VectorRecord> records, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<VectorSearchResult>> SearchAsync(string collectionName, VectorSearchParams searchParams, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<VectorSearchResult>>([]);

        public Task DeleteAsync(string collectionName, string id, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FixedChunker : ITextChunker
    {
        public Task<IEnumerable<TextChunk>> ChunkAsync(string text, int maxTokensPerChunk, int overlapTokens = 0, CancellationToken cancellationToken = default)
            => Task.FromResult<IEnumerable<TextChunk>>([]);
    }
}
