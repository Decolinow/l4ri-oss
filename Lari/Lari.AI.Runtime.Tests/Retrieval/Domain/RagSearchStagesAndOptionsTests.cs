using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Fusion;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Tests.Observability;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Domain;

[Collection(Lari.AI.Runtime.Tests.Agents.Execution.Domain.RuntimeTelemetryCollection.Name)]
public sealed class RagSearchStagesAndOptionsTests
{
    private const string Tenant = "tenant-a";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Search_AsksTheKeywordSourceWithoutWaitingForTheVectorSource()
    {
        var keywordAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keyword = new RecordingKeywordBackend(() => keywordAsked.TrySetResult());
        // The embedding only answers after the keyword source was asked: one after the other, this search would not end.
        var service = await CreateAsync(
            new HybridSearchConfig { KeywordEnabled = true }, keyword, new GatedEmbeddingGenerator(keywordAsked.Task));

        var outcome = await service.SearchCollectionWithSummaryAsync("Docs", Tenant, "access review", 5, cancellationToken: Ct);

        Assert.Equal(["vector", "keyword"], outcome.Summary.SourcesAnswered);
        Assert.Empty(outcome.Summary.Degradations);
    }

    [Theory]
    [InlineData(false, "qual é o prazo de férias")]
    [InlineData(true, "prazo férias")]
    public async Task Search_DropsFunctionWordsFromTheKeywordQueryOnlyWhenAsked(bool drop, string expected)
    {
        var keyword = new RecordingKeywordBackend();
        var service = await CreateAsync(new HybridSearchConfig { KeywordEnabled = true, KeywordDropStopWords = drop }, keyword);

        await service.SearchCollectionWithSummaryAsync("Docs", Tenant, "qual é o prazo de férias", 5, cancellationToken: Ct);

        Assert.Equal(expected, keyword.LastQuery);
    }

    [Fact]
    public async Task SearchByMetadata_LeavesOutCandidatesOfOtherSources()
    {
        var service = await CreateAsync(new HybridSearchConfig { KeywordEnabled = false }, new RecordingKeywordBackend());

        var found = await service.SearchCollectionByMetadataAsync(
            "Docs", Tenant, "access review",
            new Dictionary<string, string> { [RagMetadataKeys.ChunkIndex] = "0" }, 5, cancellationToken: Ct);

        Assert.Single(found);
    }

    [Fact]
    public async Task Search_RecordsTheDurationOfEachStage()
    {
        using var recorder = new MetricRecorder(["lari.rag.stage.duration"]);
        var service = await CreateAsync(new HybridSearchConfig { KeywordEnabled = true }, new RecordingKeywordBackend());

        await service.SearchCollectionWithSummaryAsync("Docs", Tenant, "access review", 5, cancellationToken: Ct);

        var stages = recorder.Of("lari.rag.stage.duration").Select(m => m.Tags["stage"]).ToHashSet();
        Assert.Superset(new HashSet<string> { "vector", "keyword", "fusion", "citations" }, stages);
    }

    [Fact]
    public async Task Rerank_PastItsDeadline_KeepsTheFusedOrder()
    {
        var fused = new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [new RankedResult("a", "a", 0.9, "vector"), new RankedResult("b", "b", 0.8, "vector")]
        };
        var factory = new OneRerankerFactory(new StuckReranker());
        var limited = HybridRetrievalService.FromConfig(
            new HybridSearchConfig { RerankerEnabled = true, RerankerKind = RerankerKind.Heuristic, RerankTimeoutMilliseconds = 100 }, factory);

        var outcome = await limited.RetrieveDetailedAsync("q", fused, 2, Ct);

        Assert.True(outcome.RerankerFailed);
        Assert.Equal(["a", "b"], outcome.Results.Select(result => result.Id));
    }

    [Fact]
    public void Compact_JoinsNeighbouringChunksOnceAndKeepsTheBestPosition()
    {
        var overlap = "the review happens every quarter. ";
        var results = new[]
        {
            Passage("d1", 3, overlap + "Owners sign it.", 0.9, page: 2),
            Passage("d2", 0, "Another document.", 0.8, page: 1),
            Passage("d1", 2, "Access is reviewed: " + overlap, 0.7, page: 1),
        };

        var compacted = PassageCompactor.Compact(results);

        Assert.Equal(2, compacted.Count);
        Assert.Equal("Access is reviewed: " + overlap + "Owners sign it.", compacted[0].Content);
        Assert.Equal(0.9, compacted[0].Score);
        Assert.Equal(1, compacted[0].Metadata[RagMetadataKeys.PageStart]);
        Assert.Equal(2, compacted[0].Metadata[RagMetadataKeys.PageEnd]);
    }

    [Fact]
    public void LexicalScore_ReadsTheChunkTextOnlyWhenAsked()
    {
        var hit = new VectorSearchResult(
            "1", 0.5, new Dictionary<string, object> { [RagMetadataKeys.Content] = "vacation deadline" });

        Assert.True(
            DefaultRagService.CalculateEnrichedScore(hit, "vacation deadline", lexicalIncludesContent: true)
            > DefaultRagService.CalculateEnrichedScore(hit, "vacation deadline"));
    }

    [Fact]
    public async Task Factory_EmbedsARepeatedQueryOncePerTenant()
    {
        var generator = new CapturingEmbeddingGenerator();
        var factory = new DefaultRagServiceFactory(generator, queryEmbeddingCacheLifetime: TimeSpan.FromMinutes(1));
        var store = new TestVectorStore();

        foreach (var tenant in new[] { "tenant-a", "tenant-a", "tenant-b" })
        {
            var rag = await factory.CreateAsync(store, tenant, cancellationToken: Ct);
            await rag.SearchAsync("docs", "access review", 3, Ct);
        }

        Assert.Equal(2, generator.BatchSizes.Count);
    }

    [Fact]
    public void Validation_RefusesARerankDeadlineOrCandidateLimitOutOfRange()
    {
        Assert.NotNull(HybridSearchConfigValidation.Validate(new HybridSearchConfig { RerankTimeoutMilliseconds = 0 }));
        Assert.NotNull(HybridSearchConfigValidation.Validate(new HybridSearchConfig { RerankCandidateLimit = 0 }));
    }

    private static RagQueryResult Passage(string document, int index, string content, double score, int page)
        => new(content, score, new Dictionary<string, object>
        {
            [RagMetadataKeys.DocumentId] = document,
            [RagMetadataKeys.ChunkIndex] = index,
            [RagMetadataKeys.PageStart] = page,
            [RagMetadataKeys.PageEnd] = page
        });

    private static async Task<DefaultRagManagementService> CreateAsync(
        HybridSearchConfig config,
        IKeywordRetrievalBackend keyword,
        IEmbeddingGenerator<string, Embedding<float>>? embeddings = null)
    {
        var catalog = new InMemoryRagCatalogStore();
        var now = DateTimeOffset.UtcNow;
        await catalog.UpsertCollectionAsync(new RagCollectionRecord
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
        }, Ct);
        var vectors = new TestVectorStore
        {
            SearchResults =
            [
                new VectorSearchResult("p1", 0.9, new Dictionary<string, object>
                {
                    [RagMetadataKeys.Content] = "access review",
                    [RagMetadataKeys.DocumentId] = "11111111-1111-1111-1111-111111111111",
                    [RagMetadataKeys.ChunkIndex] = 0
                })
            ]
        };
        return new DefaultRagManagementService(
            catalog,
            vectors,
            new DefaultRagService(vectors, embeddings ?? new CapturingEmbeddingGenerator()),
            new StubChunker([new TextChunk("c", 4)]),
            defaultEmbeddingDimensions: 2,
            maxTokensPerChunk: 100,
            keywordBackend: keyword,
            hybridComponentFactory: new OneRerankerFactory(null));
    }

    private sealed class OneRerankerFactory(IReranker? reranker) : IHybridRetrievalComponentFactory
    {
        public IFusionStrategy CreateFusion(HybridSearchConfig config) => new ReciprocalRankFusion(config.RrfK);

        public IReranker? CreateReranker(HybridSearchConfig config) => config.RerankerEnabled ? reranker : null;
    }

    private sealed class StuckReranker : IReranker
    {
        public string Name => "stuck";

        public async Task<IReadOnlyList<RankedResult>> RerankAsync(
            string query, IReadOnlyList<RankedResult> candidates, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return candidates;
        }
    }

    private sealed class RecordingKeywordBackend(Action? asked = null) : IKeywordRetrievalBackend
    {
        public string? LastQuery { get; private set; }

        public Task IndexAsync(
            string collectionName, string chunkId, string content, IDictionary<string, object>? metadata = null,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteAsync(string collectionName, string chunkId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<RankedResult>> SearchAsync(
            string collectionName, string query, int limit, CancellationToken cancellationToken = default)
        {
            LastQuery = query;
            asked?.Invoke();
            return Task.FromResult<IReadOnlyList<RankedResult>>([]);
        }
    }

    private sealed class GatedEmbeddingGenerator(Task gate) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public void Dispose() { }

        public async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            await gate.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return new GeneratedEmbeddings<Embedding<float>>(
                values.Select(_ => new Embedding<float>(new float[] { 1f, 0f })).ToList());
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
    }
}
