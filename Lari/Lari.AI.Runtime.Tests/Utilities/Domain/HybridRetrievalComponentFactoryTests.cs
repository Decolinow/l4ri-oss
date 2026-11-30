using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Runtime.Modules.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.Runtime.Retrieval.Reranking;
using Xunit;

namespace Lari.AI.Runtime.Tests.Utilities.Domain;

public sealed class HybridRetrievalComponentFactoryTests
{
    [Fact]
    public void CreateFusion_WeightedLinear_AppliesConfigWeights()
    {
        var factory = new HybridRetrievalComponentFactory();
        var config = new HybridSearchConfig
        {
            FusionType = FusionStrategyKind.WeightedLinear,
            WeightVector = 1.0,
            WeightKeyword = 0.0,
            WeightGraph = 0.0
        };

        var fusion = factory.CreateFusion(config);

        Assert.Equal("WeightedLinearFusion", fusion.Name);
        var fused = fusion.Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [new RankedResult("vec", "vector", 0.9, "vector")],
            ["keyword"] = [new RankedResult("kw", "keyword", 0.8, "keyword")]
        }, topK: 5);
        Assert.Equal("vec", fused[0].Id);
    }

    [Fact]
    public void CreateFusion_Rrf_UsesConfigK()
    {
        var factory = new HybridRetrievalComponentFactory();
        var config = new HybridSearchConfig
        {
            FusionType = FusionStrategyKind.ReciprocalRankFusion,
            RrfK = 2
        };

        var fusion = factory.CreateFusion(config);

        Assert.Equal("ReciprocalRankFusion", fusion.Name);
        var vectorOnly = new RankedResult("vec-only", "v", 1.0, "vector");
        var keywordOnly = new RankedResult("kw-only", "k", 1.0, "keyword");
        var fused = fusion.Fuse(new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] = [vectorOnly],
            ["keyword"] = [keywordOnly]
        }, topK: 5);

        Assert.Contains(fused, r => r.Id == "vec-only" || r.Id == "kw-only");
        Assert.Equal(2, fused.Count);
    }

    [Fact]
    public void CreateReranker_WhenRerankerDisabled_ReturnsNull()
    {
        var factory = new HybridRetrievalComponentFactory();

        Assert.Null(factory.CreateReranker(new HybridSearchConfig
        {
            RerankerEnabled = false,
            RerankerKind = RerankerKind.Heuristic
        }));
        Assert.Null(factory.CreateReranker(new HybridSearchConfig
        {
            RerankerEnabled = true,
            RerankerKind = RerankerKind.None
        }));
    }

    [Fact]
    public void CreateReranker_Heuristic_ReturnsHeuristicReranker()
    {
        var factory = new HybridRetrievalComponentFactory();

        var reranker = factory.CreateReranker(new HybridSearchConfig
        {
            RerankerEnabled = true,
            RerankerKind = RerankerKind.Heuristic
        });

        Assert.IsType<HeuristicReranker>(reranker);
    }

    [Fact]
    public void CreateReranker_ChatModelWithoutChatClient_ReturnsNull()
    {
        var factory = new HybridRetrievalComponentFactory();

        var reranker = factory.CreateReranker(new HybridSearchConfig
        {
            RerankerEnabled = true,
            RerankerKind = RerankerKind.ChatModel,
            RerankModelId = "model-x"
        });

        Assert.Null(reranker);
    }
}

public sealed class HybridRetrievalServiceConfigTests
{
    private static RankedResult Result(string id, string content, double score)
        => new(id, content, score, "vector");

    [Fact]
    public async Task RetrieveAsync_MaxResultsCapsRequestedTopK()
    {
        var service = HybridRetrievalService.FromConfig(
            new HybridSearchConfig { MaxResults = 2 },
            new HybridRetrievalComponentFactory());
        var results = new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] =
            [
                Result("a", "a", 1.0),
                Result("b", "b", 0.9),
                Result("c", "c", 0.8),
                Result("d", "d", 0.7)
            ]
        };

        var fused = await service.RetrieveAsync(
            "query",
            results,
            topK: 10,
            TestContext.Current.CancellationToken);

        Assert.Equal(2, fused.Count);
    }

    /// <summary>
    /// R2.3 acceptance: two collections with different configs score the
    /// same query differently — one weights vector, the other keyword.
    /// </summary>
    [Fact]
    public async Task TwoCollectionsWithDifferentConfigs_ScoreSameQueryDifferently()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectorWeighted = Collection(
            new HybridSearchConfig
            {
                VectorEnabled = true,
                KeywordEnabled = true,
                FusionType = FusionStrategyKind.WeightedLinear,
                WeightVector = 1.0,
                WeightKeyword = 0.0
            });
        var keywordWeighted = Collection(
            new HybridSearchConfig
            {
                VectorEnabled = true,
                KeywordEnabled = true,
                FusionType = FusionStrategyKind.WeightedLinear,
                WeightVector = 0.0,
                WeightKeyword = 1.0
            });
        await catalog.UpsertCollectionAsync(
            vectorWeighted, TestContext.Current.CancellationToken);
        await catalog.UpsertCollectionAsync(
            keywordWeighted, TestContext.Current.CancellationToken);

        var moduleDefaults = new ModuleDerivedSearchConfigProvider(
            new InMemoryModuleRegistry([]),
            new InMemoryModuleEnablementStore());
        var resolver = new DefaultRagSearchConfigResolver(
            moduleDefaults,
            catalog,
            new InMemoryRagPolicyStore());
        var componentFactory = new HybridRetrievalComponentFactory();

        var resultsByStrategy = new Dictionary<string, IReadOnlyList<RankedResult>>
        {
            ["vector"] =
            [
                Result("vec-only", "vector doc", 0.9),
                Result("shared", "shared doc", 0.5)
            ],
            ["keyword"] =
            [
                new RankedResult("kw-only", "keyword doc", 0.8, "keyword"),
                new RankedResult("shared", "shared doc", 0.4, "keyword")
            ]
        };

        var vectorEffective = await resolver.ResolveAsync(
            vectorWeighted.Id,
            "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);
        var keywordEffective = await resolver.ResolveAsync(
            keywordWeighted.Id,
            "tenant-a",
            cancellationToken: TestContext.Current.CancellationToken);

        var vectorService = HybridRetrievalService.FromConfig(
            vectorEffective.HybridSearch, componentFactory);
        var keywordService = HybridRetrievalService.FromConfig(
            keywordEffective.HybridSearch, componentFactory);

        var vectorFused = await vectorService.RetrieveAsync(
            "query", resultsByStrategy, topK: 5, TestContext.Current.CancellationToken);
        var keywordFused = await keywordService.RetrieveAsync(
            "query", resultsByStrategy, topK: 5, TestContext.Current.CancellationToken);

        Assert.Equal("vec-only", vectorFused[0].Id);
        Assert.Equal("kw-only", keywordFused[0].Id);
    }

    private static RagCollectionRecord Collection(HybridSearchConfig hybridConfig)
        => new()
        {
            Id = Guid.NewGuid(),
            TenantId = "tenant-a",
            Name = "test-coll",
            Description = "test",
            VectorStoreName = "qdrant",
            EmbeddingDimensions = 1536,
            IsEnabled = true,
            HybridConfig = hybridConfig,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
}
