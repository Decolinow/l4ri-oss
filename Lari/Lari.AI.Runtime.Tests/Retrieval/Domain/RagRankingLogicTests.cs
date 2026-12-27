using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>Ranking logic of the RAG search through the management service: graph re-scoring order, the cap, the floor, policy precedence.</summary>
public sealed class RagRankingLogicTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class EntityGraphStore(IReadOnlyDictionary<string, IReadOnlyList<GraphEntity>> entitiesByChunk) : IGraphDocumentStore
    {
        public ModuleCategory? RequiredCategory => ModuleCategory.GraphStorage;

        public Task IndexDocumentAsync(GraphDocument document, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<GraphChunk>> SearchAsync(string tenantId, string query, int limit = 10, Guid? collectionId = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GraphChunk>>([]);

        public Task<IReadOnlyList<GraphEntity>> GetChunkEntitiesAsync(string tenantId, string chunkId, CancellationToken cancellationToken = default)
            => Task.FromResult(entitiesByChunk.TryGetValue(chunkId, out var entities) ? entities : []);
    }

    private sealed class FixedEntityExtractor(params string[] names) : IEntityExtractor
    {
        public string Name => "fixed";

        public Task<IReadOnlyList<GraphEntity>> ExtractAsync(string content, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GraphEntity>>(names.Select(name => new GraphEntity($"e-{name}", name, "topic", name.ToLowerInvariant())).ToList());
    }

    private sealed class EchoExpander(params string[] answers) : IQueryExpander
    {
        public string Name => "echo";

        public Task<IReadOnlyList<string>> ExpandAsync(string query, int count = 3, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(answers);
    }

    private static VectorSearchResult Hit(string documentId, int chunkIndex, double score, string content, int? importance = null, string? title = null)
    {
        var metadata = new Dictionary<string, object>
        {
            [RagMetadataKeys.Content] = content,
            [RagMetadataKeys.DocumentId] = documentId,
            [RagMetadataKeys.ChunkIndex] = chunkIndex
        };
        if (importance is { } value)
        {
            metadata[RagMetadataKeys.Importance] = value;
        }

        if (title is not null)
        {
            metadata[RagMetadataKeys.Title] = title;
        }

        return new VectorSearchResult($"{documentId}-{chunkIndex}", score, metadata);
    }

    private static async Task<(DefaultRagManagementService Service, RagCollectionRecord Collection)> CreateAsync(
        HybridSearchConfig config,
        IReadOnlyList<VectorSearchResult> hits,
        IGraphDocumentStore? graph = null,
        IEntityExtractor? extractor = null,
        IQueryExpander? expander = null,
        string tenantId = "tenant-a",
        IGraphRetrievalBackend? graphBackend = null)
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new TestVectorStore { SearchResults = hits };
        var now = DateTimeOffset.UtcNow;
        var collection = new RagCollectionRecord
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Name = "Docs",
            Description = string.Empty,
            VectorStoreName = "docs",
            EmbeddingDimensions = 2,
            IsEnabled = true,
            HybridConfig = config,
            CreatedAt = now,
            UpdatedAt = now
        };
        await catalog.UpsertCollectionAsync(collection, cancellationToken: Ct);
        var service = new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
            new StubChunker([new TextChunk("c", 4)]),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 100,
            graphDocumentStore: graph ?? new FakeGraphDocumentStore(),
            entityExtractor: extractor,
            queryExpander: expander,
            graphBackend: graphBackend,
            hybridComponentFactory: graphBackend is null ? null : new HybridRetrievalComponentFactory());
        return (service, collection);
    }

    [Fact]
    public async Task GraphRescoring_PutsAChunkWithTheQueryEntityAheadOfAHigherSimilarityChunkWithout()
    {
        var graph = new EntityGraphStore(new Dictionary<string, IReadOnlyList<GraphEntity>>
        {
            ["docB-0"] = [new GraphEntity("e-refund", "Refund", "topic", "refund")]
        });
        var (service, collection) = await CreateAsync(
            new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, MaxResults = 10 },
            [Hit("docA", 0, 0.60, "generic text"), Hit("docB", 0, 0.55, "refund text")],
            graph,
            new FixedEntityExtractor("Refund"));

        var results = await service.SearchAsync(collection.Id, "tenant-a", "refund", 5, Ct);

        Assert.Equal(["refund text", "generic text"], results.Select(result => result.Content));
        Assert.True(results[0].Score > results[1].Score);
        Assert.Equal(1.0, (double)results[0].Metadata["graphScore"]);
    }

    [Fact]
    public async Task GraphRescoring_IsNotAppliedUnderGraphVectorFusion_SoTheGraphIsNotCountedTwice()
    {
        // The same data as the re-scoring test above: with the default fusion the graph term lifts the second chunk.
        var graph = new EntityGraphStore(new Dictionary<string, IReadOnlyList<GraphEntity>>
        {
            ["docB-0"] = [new GraphEntity("e-refund", "Refund", "topic", "refund")]
        });
        var (service, collection) = await CreateAsync(
            new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, FusionType = FusionStrategyKind.GraphVector, MaxResults = 10 },
            [Hit("docA", 0, 0.60, "generic text"), Hit("docB", 0, 0.55, "refund text")],
            graph,
            new FixedEntityExtractor("Refund"));

        var results = await service.SearchAsync(collection.Id, "tenant-a", "refund", 5, Ct);

        Assert.Equal(["generic text", "refund text"], results.Select(result => result.Content));
        Assert.All(results, result => Assert.DoesNotContain("graphScore", result.Metadata.Keys));
    }

    private sealed class NoCandidatesGraphBackend : IGraphRetrievalBackend
    {
        public Task<IReadOnlyList<RankedResult>> SearchAsync(string tenantId, string query, int limit, Guid? collectionId = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RankedResult>>([]);
    }

    [Fact]
    public async Task GraphRescoring_IsNotAppliedWhenTheGraphSourceIsFused_SoTheGraphIsCountedOnce()
    {
        var graph = new EntityGraphStore(new Dictionary<string, IReadOnlyList<GraphEntity>>
        {
            ["docB-0"] = [new GraphEntity("e-refund", "Refund", "topic", "refund")]
        });
        var (service, collection) = await CreateAsync(
            new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, MaxResults = 10 },
            [Hit("docA", 0, 0.60, "generic text"), Hit("docB", 0, 0.55, "refund text")],
            graph,
            new FixedEntityExtractor("Refund"),
            graphBackend: new NoCandidatesGraphBackend());

        var results = await service.SearchAsync(collection.Id, "tenant-a", "refund", 5, Ct);

        Assert.Equal(["generic text", "refund text"], results.Select(result => result.Content));
        Assert.All(results, result => Assert.DoesNotContain("graphScore", result.Metadata.Keys));
    }

    [Fact]
    public async Task GraphRescoring_TheGraphWeightIsConfigurable()
    {
        var graph = new EntityGraphStore(new Dictionary<string, IReadOnlyList<GraphEntity>>
        {
            ["docB-0"] = [new GraphEntity("e-refund", "Refund", "topic", "refund")]
        });
        var hits = new[] { Hit("docA", 0, 0.60, "generic text"), Hit("docB", 0, 0.55, "refund text") };

        // A graph weight of 0 leaves the vector order and ignores the graph term.
        var (offService, offCollection) = await CreateAsync(
            new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, MaxResults = 10, GraphRescoreWeight = 0 },
            hits, graph, new FixedEntityExtractor("Refund"));
        var off = await offService.SearchAsync(offCollection.Id, "tenant-a", "refund", 5, Ct);
        Assert.Equal(["generic text", "refund text"], off.Select(result => result.Content));

        // The default weight (0.25) still lifts the chunk with the query entity.
        var (onService, onCollection) = await CreateAsync(
            new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, MaxResults = 10 },
            hits, graph, new FixedEntityExtractor("Refund"));
        var on = await onService.SearchAsync(onCollection.Id, "tenant-a", "refund", 5, Ct);
        Assert.Equal(["refund text", "generic text"], on.Select(result => result.Content));
        Assert.Equal(0.55 * 0.50 + 0.5 * 0.15 + 0.25, on[0].Score, 6);
    }

    [Fact]
    public async Task GraphRescoring_NoMatchingEntityKeepsTheVectorOrderAndScores()
    {
        var (service, collection) = await CreateAsync(
            new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, MaxResults = 10 },
            [Hit("docA", 0, 0.60, "first"), Hit("docB", 0, 0.55, "second")],
            new EntityGraphStore(new Dictionary<string, IReadOnlyList<GraphEntity>>()),
            new FixedEntityExtractor("Refund"));

        var results = await service.SearchAsync(collection.Id, "tenant-a", "refund", 5, Ct);

        Assert.Equal(["first", "second"], results.Select(result => result.Content));
        Assert.All(results, result => Assert.Equal(0.0, (double)result.Metadata["graphScore"]));
    }

    [Fact]
    public async Task GraphRescoring_AnImportanceOutsideOneToFiveCannotLiftAScoreAboveTheRange()
    {
        var (service, collection) = await CreateAsync(
            new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, MaxResults = 10 },
            [Hit("docA", 0, 0.30, "high", importance: 50), Hit("docB", 0, 0.30, "five", importance: 5)],
            new EntityGraphStore(new Dictionary<string, IReadOnlyList<GraphEntity>>()),
            new FixedEntityExtractor("Refund"));

        var results = await service.SearchAsync(collection.Id, "tenant-a", "refund", 5, Ct);

        // 50 counts as 5: both chunks score the same, and the first stays first.
        Assert.Equal(results[0].Score, results[1].Score, 12);
        Assert.Equal(["high", "five"], results.Select(result => result.Content));
    }

    [Fact]
    public async Task GraphRescoring_TheLexicalTermUsesWholeWordsNotSubstrings()
    {
        var (service, collection) = await CreateAsync(
            new HybridSearchConfig { VectorEnabled = true, GraphEnabled = true, MaxResults = 10 },
            [Hit("docA", 0, 0.50, "category text", title: "Product category"), Hit("docB", 0, 0.50, "cat text", title: "The cat")],
            new EntityGraphStore(new Dictionary<string, IReadOnlyList<GraphEntity>>()),
            new FixedEntityExtractor("Cat"));

        var results = await service.SearchAsync(collection.Id, "tenant-a", "cat", 5, Ct);

        // "cat" is a whole word of the second title only; it is not a match inside "category".
        Assert.Equal("cat text", results[0].Content);
        Assert.Equal(0.0, (double)results.Single(result => result.Content == "category text").Metadata["lexicalScore"]);
        Assert.True((double)results.Single(result => result.Content == "cat text").Metadata["lexicalScore"] > 0);
    }

    [Fact]
    public async Task Search_AStoredMaxResultsBelowOneStillReturnsOneResultOnTheMultiQueryPath()
    {
        var (service, collection) = await CreateAsync(
            new HybridSearchConfig { MaxResults = 0, HyDEEnabled = true, HyDECount = 1 },
            [Hit("docA", 0, 0.60, "first"), Hit("docB", 0, 0.50, "second")],
            expander: new EchoExpander("a hypothetical answer"));

        var results = await service.SearchAsync(collection.Id, "tenant-a", "question", 5, Ct);

        Assert.Single(results);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(0, 1)]
    [InlineData(-4, 1)]
    public async Task Search_TheResultCapIsTheSmallerOfTheRequestAndMaxResults_NeverBelowOne(int requested, int expected)
    {
        var hits = Enumerable.Range(0, 8).Select(i => Hit($"doc{i}", 0, 0.9 - i * 0.05, $"text {i}")).ToList();
        var (service, collection) = await CreateAsync(new HybridSearchConfig { MaxResults = 3 }, hits);

        var results = await service.SearchAsync(collection.Id, "tenant-a", "query", requested, Ct);

        Assert.Equal(expected, results.Count);
    }

    [Fact]
    public async Task Search_AScoreFloorKeepsAResultThatScoresExactlyTheFloorAndDropsTheRest()
    {
        var hits = new[] { Hit("docA", 0, 0.80, "high"), Hit("docB", 0, 0.40, "low") };
        var (probe, probeCollection) = await CreateAsync(new HybridSearchConfig(), hits);
        var scores = (await probe.SearchAsync(probeCollection.Id, "tenant-a", "query", 5, Ct)).Select(result => result.Score).ToArray();

        var (floorAtHigh, collectionAtHigh) = await CreateAsync(new HybridSearchConfig { MinScore = scores[0] }, hits);
        var (floorAboveAll, collectionAboveAll) = await CreateAsync(new HybridSearchConfig { MinScore = scores[0] + 0.001 }, hits);

        Assert.Equal(["high"], (await floorAtHigh.SearchAsync(collectionAtHigh.Id, "tenant-a", "query", 5, Ct)).Select(result => result.Content));
        Assert.Empty(await floorAboveAll.SearchAsync(collectionAboveAll.Id, "tenant-a", "query", 5, Ct));
    }

    [Fact]
    public async Task Search_ANonFiniteStoredFloorIsIgnoredRatherThanDroppingEverything()
    {
        var (service, collection) = await CreateAsync(
            new HybridSearchConfig { MinScore = double.NaN },
            [Hit("docA", 0, 0.80, "high")]);

        Assert.Single(await service.SearchAsync(collection.Id, "tenant-a", "query", 5, Ct));
    }

    [Fact]
    public async Task GraphRetrievalBackend_CarriesTheDocumentIdSoADocumentFilterAndACitationWork()
    {
        var store = new InMemoryGraphDocumentStore();
        var documentId = Guid.CreateVersion7();
        await store.IndexDocumentAsync(new GraphDocument(documentId, "tenant-a", "Handbook", "handbook.md",
        [
            new GraphChunk($"{documentId}-0", 0, "Refund rules", "Policies", "paragraph"),
            new GraphChunk($"{documentId}-1", 1, "Shipping rules", "Policies", "paragraph")
        ]), Ct);
        var backend = new GraphRetrievalBackend(store);

        var found = await backend.SearchAsync("tenant-a", "refund", 5, cancellationToken: Ct);
        var filtered = await GraphCandidateSource.SearchAsync(
            backend, "tenant-a", "refund", 5, TimeSpan.FromSeconds(5), documentId.ToString(), null,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct);
        var otherDocument = await GraphCandidateSource.SearchAsync(
            backend, "tenant-a", "refund", 5, TimeSpan.FromSeconds(5), Guid.CreateVersion7().ToString(), null,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct);

        Assert.Equal(documentId.ToString(), Assert.Single(found).Metadata![RagMetadataKeys.DocumentId]);
        Assert.Equal($"{documentId}-0", Assert.Single(filtered).Id);
        Assert.Empty(otherDocument);
    }
}
