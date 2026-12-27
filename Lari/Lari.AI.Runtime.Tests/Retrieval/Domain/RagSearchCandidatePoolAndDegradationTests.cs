using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Fusion;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

/// <summary>
/// The collection search works on a candidate pool deeper than the final list, judges the relevance floor only on scores of the stage it
/// was set for, runs the reranker on the vector-only path, and reports what degraded instead of returning a silent empty list.
/// </summary>
[Collection(Lari.AI.Runtime.Tests.Agents.Execution.Domain.RuntimeTelemetryCollection.Name)]
public sealed class RagSearchCandidatePoolAndDegradationTests
{
    private const string Tenant = "tenant-a";
    private static readonly Guid DocumentId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Search_AsksEverySourceForThePool_AndTheRerankerSeesMoreCandidatesThanTheFinalList()
    {
        var reranker = new RecordingReranker();
        var keyword = new ListKeywordBackend(Enumerable.Range(10, 8).Select(index => Chunk(index, 8 - (index - 10))).ToArray());
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { KeywordEnabled = true, RerankerEnabled = true, RerankerKind = RerankerKind.Heuristic, MaxResults = 3 },
            keyword, reranker, vector: Enumerable.Range(0, 8).Select(index => VectorHit(index, 0.9 - index * 0.01)).ToArray());

        var results = await fixture.Service.SearchAsync(fixture.Collection.Id, Tenant, "access review", limit: 3, cancellationToken: Ct);

        Assert.Equal(20, keyword.LastLimit);
        Assert.Equal(80, fixture.Vectors.LastSearchLimit);
        Assert.Equal(16, Assert.Single(reranker.CandidateCounts));
        Assert.Equal(3, results.Count);
    }

    [Fact]
    public async Task Search_ATargetAtRankFourInBothSources_ComesBackInTheTopThree()
    {
        // The target is the fourth of both lists: with lists cut at k = 3 it was never fetched.
        var vector = new[] { VectorHit(0, 0.95), VectorHit(1, 0.94), VectorHit(2, 0.93), VectorHit(7, 0.92) };
        var keyword = new ListKeywordBackend([Chunk(20, 5), Chunk(21, 4), Chunk(22, 3), Chunk(7, 2)]);
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { KeywordEnabled = true, MaxResults = 3 }, keyword, reranker: null, vector);

        var results = await fixture.Service.SearchAsync(fixture.Collection.Id, Tenant, "access review", limit: 3, cancellationToken: Ct);

        Assert.Equal(3, results.Count);
        Assert.Contains(results, result => Convert.ToInt32(result.Metadata[RagMetadataKeys.ChunkIndex]) == 7);
    }

    [Fact]
    public async Task Search_WithARerankerThatThrows_StillReturnsResultsDespiteTheFloor_AndSaysSo()
    {
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { KeywordEnabled = true, RerankerEnabled = true, RerankerKind = RerankerKind.Heuristic, MinScore = 0.3 },
            new ListKeywordBackend([Chunk(1, 3), Chunk(2, 2)]), new ThrowingReranker(), [VectorHit(1, 0.9), VectorHit(2, 0.8)]);

        var outcome = await fixture.Service.SearchCollectionWithSummaryAsync("Docs", Tenant, "access review", 5, cancellationToken: Ct);

        Assert.NotEmpty(outcome.Results);
        Assert.True(outcome.Summary.ScoreFloorSkipped);
        Assert.Contains("reranker:failed", outcome.Summary.Degradations);
        Assert.Contains("score-floor:skipped", outcome.Summary.Degradations);
        Assert.Equal(0, outcome.Summary.RemovedByScoreFloor);
    }

    [Fact]
    public async Task Search_WithARerankerThatGivesTheCandidatesBack_SkipsTheFloorInsteadOfJudgingFusionScores()
    {
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { KeywordEnabled = true, RerankerEnabled = true, RerankerKind = RerankerKind.Heuristic, MinScore = 0.3 },
            new ListKeywordBackend([Chunk(1, 3), Chunk(2, 2)]), new BlockedReranker(), [VectorHit(1, 0.9), VectorHit(2, 0.8)]);

        var outcome = await fixture.Service.SearchCollectionWithSummaryAsync("Docs", Tenant, "access review", 5, cancellationToken: Ct);

        Assert.Equal(2, outcome.Results.Count);
        Assert.Contains("reranker:not-applied", outcome.Summary.Degradations);
        Assert.True(outcome.Summary.ScoreFloorSkipped);
    }

    [Fact]
    public async Task Search_WithAWorkingReranker_AppliesTheFloorToItsScores_AndCountsWhatItRemoved()
    {
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { KeywordEnabled = true, RerankerEnabled = true, RerankerKind = RerankerKind.Heuristic, MinScore = 0.7 },
            new ListKeywordBackend([Chunk(1, 3), Chunk(2, 2), Chunk(3, 1)]), new RecordingReranker(), [VectorHit(1, 0.9), VectorHit(2, 0.8), VectorHit(3, 0.7)]);

        var outcome = await fixture.Service.SearchCollectionWithSummaryAsync("Docs", Tenant, "access review", 5, cancellationToken: Ct);

        Assert.False(outcome.Summary.ScoreFloorSkipped);
        Assert.True(outcome.Summary.RemovedByScoreFloor > 0);
        Assert.All(outcome.Results, result => Assert.True(result.Score >= 0.7));
        Assert.DoesNotContain("score-floor:skipped", outcome.Summary.Degradations);
    }

    [Fact]
    public async Task Search_OnTheVectorOnlyPath_RunsTheRerankerAndReturnsItsOrder()
    {
        var reranker = new RecordingReranker();
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { RerankerEnabled = true, RerankerKind = RerankerKind.Heuristic },
            keyword: null, reranker, [VectorHit(1, 0.9), VectorHit(2, 0.8), VectorHit(3, 0.7)]);

        var outcome = await fixture.Service.SearchCollectionWithSummaryAsync("Docs", Tenant, "access review", 5, cancellationToken: Ct);

        Assert.Single(reranker.CandidateCounts);
        // The fake reranker reverses the candidates.
        Assert.Equal([3, 2, 1], outcome.Results.Select(result => Convert.ToInt32(result.Metadata[RagMetadataKeys.ChunkIndex])));
        Assert.Empty(outcome.Summary.Degradations);
    }

    [Fact]
    public async Task Search_OnTheVectorOnlyPath_RunsTheRerankerInsideTheUsageScopeOfTheTenantAndCollection()
    {
        // The reranker is a billed model call: on the vector-only path too it must be attributed to the tenant and the collection.
        var reranker = new ScopeCapturingReranker();
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { RerankerEnabled = true, RerankerKind = RerankerKind.Heuristic },
            keyword: null, reranker, [VectorHit(1, 0.9), VectorHit(2, 0.8)]);

        await fixture.Service.SearchCollectionWithSummaryAsync("Docs", Tenant, "access review", 5, cancellationToken: Ct);

        var attribution = Assert.Single(reranker.Scopes);
        Assert.NotNull(attribution);
        Assert.Equal(Tenant, attribution!.TenantId);
        Assert.Equal("Docs", attribution.Collection);
        Assert.Equal("rag", attribution.ModuleName);
    }

    [Fact]
    public async Task Search_OnTheVectorOnlyPath_WithAFailingReranker_KeepsTheVectorOrderAndReports()
    {
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { RerankerEnabled = true, RerankerKind = RerankerKind.Heuristic, MinScore = 0.5 },
            keyword: null, new ThrowingReranker(), [VectorHit(1, 0.9), VectorHit(2, 0.8)]);

        var outcome = await fixture.Service.SearchCollectionWithSummaryAsync("Docs", Tenant, "access review", 5, cancellationToken: Ct);

        Assert.Equal([1, 2], outcome.Results.Select(result => Convert.ToInt32(result.Metadata[RagMetadataKeys.ChunkIndex])));
        Assert.Contains("reranker:failed", outcome.Summary.Degradations);
    }

    [Fact]
    public async Task Search_WhenTheOnlyEnabledSourceFails_ReportsAnUnavailableSearch_NotAnEmptyOne()
    {
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { VectorEnabled = false, KeywordEnabled = true },
            new ThrowingKeywordBackend(), reranker: null, vector: []);

        var outcome = await fixture.Service.SearchCollectionWithSummaryAsync("Docs", Tenant, "access review", 5, cancellationToken: Ct);

        Assert.Empty(outcome.Results);
        Assert.True(outcome.Summary.IsUnavailable);
        Assert.Contains("keyword:failed", outcome.Summary.Degradations);
        Assert.Equal(["keyword"], outcome.Summary.SourcesRequested);
        Assert.Empty(outcome.Summary.SourcesAnswered);
    }

    [Fact]
    public async Task Search_WhenOneOfTwoSourcesFails_IsDegradedButNotUnavailable_AndCountsTheDegradation()
    {
        using var recorder = new Lari.AI.Runtime.Tests.Observability.MetricRecorder(["lari.rag.query.degraded"]);
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { KeywordEnabled = true }, new ThrowingKeywordBackend(), reranker: null, [VectorHit(1, 0.9)]);

        var outcome = await fixture.Service.SearchCollectionWithSummaryAsync("Docs", Tenant, "access review", 5, cancellationToken: Ct);

        Assert.NotEmpty(outcome.Results);
        Assert.True(outcome.Summary.IsDegraded);
        Assert.False(outcome.Summary.IsUnavailable);
        Assert.Equal(["vector"], outcome.Summary.SourcesAnswered);
        var measurement = Assert.Single(recorder.Of("lari.rag.query.degraded"));
        Assert.Equal("keyword", measurement.Tags["stage"]);
    }

    [Fact]
    public async Task Search_WithoutAnyProblem_ReportsNothingDegraded()
    {
        var fixture = await Fixture.CreateAsync(
            new HybridSearchConfig { KeywordEnabled = true }, new ListKeywordBackend([Chunk(1, 2)]), reranker: null, [VectorHit(1, 0.9)]);

        var outcome = await fixture.Service.SearchCollectionWithSummaryAsync("Docs", Tenant, "access review", 5, cancellationToken: Ct);

        Assert.False(outcome.Summary.IsDegraded);
        Assert.Equal(["vector", "keyword"], outcome.Summary.SourcesAnswered.Order(StringComparer.Ordinal).Reverse());
    }

    [Fact]
    public void CandidatePool_DefaultsToFourTimesKWithAFloorOfTwentyAndACeilingOfAHundred()
    {
        var config = new HybridSearchConfig();

        Assert.Equal(20, config.EffectiveCandidatePool(3));
        Assert.Equal(20, config.EffectiveCandidatePool(5));
        Assert.Equal(40, config.EffectiveCandidatePool(10));
        Assert.Equal(80, config.EffectiveCandidatePool(20));
        Assert.Equal(10, new HybridSearchConfig { CandidatePoolSize = 10 }.EffectiveCandidatePool(10));
        Assert.Equal(7, new HybridSearchConfig { CandidatePoolSize = 2 }.EffectiveCandidatePool(7));
        Assert.Null(HybridSearchConfigValidation.Validate(new HybridSearchConfig { CandidatePoolSize = 100 }));
        Assert.NotNull(HybridSearchConfigValidation.Validate(new HybridSearchConfig { CandidatePoolSize = 101 }));
        Assert.NotNull(HybridSearchConfigValidation.Validate(new HybridSearchConfig { CandidatePoolSize = 0 }));
    }

    private static VectorSearchResult VectorHit(int chunkIndex, double score)
        => new(
            Guid.CreateVersion7().ToString(),
            score,
            new Dictionary<string, object>
            {
                [RagMetadataKeys.Content] = $"Vector passage {chunkIndex} about access review.",
                [RagMetadataKeys.DocumentId] = DocumentId.ToString(),
                [RagMetadataKeys.ChunkIndex] = chunkIndex
            });

    private static RankedResult Chunk(int chunkIndex, double score)
        => new(
            $"{DocumentId}-{chunkIndex}",
            $"Keyword passage {chunkIndex} about access review.",
            score,
            "keyword",
            new Dictionary<string, object>
            {
                [RagMetadataKeys.DocumentId] = DocumentId.ToString(),
                [RagMetadataKeys.ChunkIndex] = chunkIndex
            });

    private sealed class ListKeywordBackend(IReadOnlyList<RankedResult> results) : IKeywordRetrievalBackend
    {
        public int LastLimit { get; private set; }

        public Task IndexAsync(string collectionName, string chunkId, string content, IDictionary<string, object>? metadata = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query, int limit, CancellationToken cancellationToken = default)
        {
            LastLimit = limit;
            return Task.FromResult<IReadOnlyList<RankedResult>>(results.Take(limit).ToArray());
        }
    }

    private sealed class ThrowingKeywordBackend : IKeywordRetrievalBackend
    {
        public Task IndexAsync(string collectionName, string chunkId, string content, IDictionary<string, object>? metadata = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RankedResult>> SearchAsync(string collectionName, string query, int limit, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The keyword index is down.");
    }

    /// <summary>Reverses the candidates and scores them by position, like the chat reranker does.</summary>
    private sealed class RecordingReranker : IReranker
    {
        public List<int> CandidateCounts { get; } = [];

        public string Name => "recording";

        public Task<IReadOnlyList<RankedResult>> RerankAsync(string query, IReadOnlyList<RankedResult> candidates, CancellationToken cancellationToken = default)
        {
            CandidateCounts.Add(candidates.Count);
            IReadOnlyList<RankedResult> result = candidates
                .Reverse()
                .Select((candidate, index) => candidate with { Score = 1.0 - (double)index / candidates.Count, Strategy = Name })
                .ToArray();
            return Task.FromResult(result);
        }
    }

    private sealed class ScopeCapturingReranker : IReranker
    {
        public List<Lari.AI.Core.Billing.Domain.ModelCallAttribution?> Scopes { get; } = [];

        public string Name => "scope-capturing";

        public Task<IReadOnlyList<RankedResult>> RerankAsync(string query, IReadOnlyList<RankedResult> candidates, CancellationToken cancellationToken = default)
        {
            Scopes.Add(Lari.AI.Core.Billing.Domain.ModelCallUsageScope.Current);
            return Task.FromResult<IReadOnlyList<RankedResult>>(candidates.Reverse().ToArray());
        }
    }

    private sealed class ThrowingReranker : IReranker
    {
        public string Name => "throwing";

        public Task<IReadOnlyList<RankedResult>> RerankAsync(string query, IReadOnlyList<RankedResult> candidates, CancellationToken cancellationToken = default)
            => throw new HttpRequestException("Rate limited.");
    }

    /// <summary>Gives the candidates back untouched, as a reranker whose budget is used up does.</summary>
    private sealed class BlockedReranker : IReranker
    {
        public string Name => "blocked";

        public Task<IReadOnlyList<RankedResult>> RerankAsync(string query, IReadOnlyList<RankedResult> candidates, CancellationToken cancellationToken = default)
            => Task.FromResult(candidates);
    }

    private sealed class FakeFactory(IReranker? reranker) : IHybridRetrievalComponentFactory
    {
        public IFusionStrategy CreateFusion(HybridSearchConfig config) => new ReciprocalRankFusion(config.RrfK);

        public IReranker? CreateReranker(HybridSearchConfig config) => config.RerankerEnabled ? reranker : null;
    }

    private sealed class Fixture
    {
        public required DefaultRagManagementService Service { get; init; }
        public required TestVectorStore Vectors { get; init; }
        public required RagCollectionRecord Collection { get; init; }

        public static async Task<Fixture> CreateAsync(
            HybridSearchConfig config,
            IKeywordRetrievalBackend? keyword,
            IReranker? reranker,
            IReadOnlyList<VectorSearchResult> vector)
        {
            var catalog = new InMemoryRagCatalogStore();
            var now = DateTimeOffset.UtcNow;
            var collection = new RagCollectionRecord
            {
                Id = Guid.CreateVersion7(),
                TenantId = Tenant,
                Name = "Docs",
                Description = string.Empty,
                VectorStoreName = "docs-tenant-a",
                EmbeddingDimensions = 2,
                IsEnabled = true,
                HybridConfig = config,
                CreatedAt = now,
                UpdatedAt = now
            };
            await catalog.UpsertCollectionAsync(collection, Ct);
            var vectors = new TestVectorStore { SearchResults = vector };
            var service = new DefaultRagManagementService(
                catalog,
                vectors,
                new DefaultRagService(vectors, new CapturingEmbeddingGenerator()),
                new StubChunker([new TextChunk("c", 4)]),
                defaultEmbeddingDimensions: 2,
                maxTokensPerChunk: 100,
                graphDocumentStore: new FakeGraphDocumentStore(),
                keywordBackend: keyword,
                hybridComponentFactory: new FakeFactory(reranker));
            return new Fixture { Service = service, Vectors = vectors, Collection = collection };
        }
    }
}
