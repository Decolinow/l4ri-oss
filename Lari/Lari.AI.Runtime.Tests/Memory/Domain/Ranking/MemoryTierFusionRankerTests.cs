using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Runtime.Memory.Ranking;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain.Ranking;

/// <summary>The two tier fusion rankers and the base ranking of the graph strategy: what each computes, that its strategy is truthful and that it honours the tier weights.</summary>
public sealed class MemoryTierFusionRankerTests
{
    private static MemorySearchResult Memory(string id, double score, DateTimeOffset? createdAt = null)
        => new(id, $"content {id}", score, "session", "category", 3, "reason", createdAt ?? DateTimeOffset.UnixEpoch);

    private static MemoryRankingPolicy Policy(int finalTopK = 10, IReadOnlyDictionary<string, double>? weights = null, int? rrfK = null)
        => MemoryRankingPolicy.CreateDefault("tenant-a") with { FinalTopK = finalTopK, TierWeights = weights, RrfK = rrfK };

    private static Dictionary<string, IReadOnlyList<MemorySearchResult>> Tiers(
        IReadOnlyList<MemorySearchResult> fulltext, IReadOnlyList<MemorySearchResult> vector)
        => new() { ["fulltext"] = fulltext, ["vector"] = vector };

    [Fact]
    public void EveryRankerReportsTheStrategyItImplements()
    {
        Assert.Equal(MemoryRankingStrategyKind.ReciprocalRankFusion, new ReciprocalRankFusionMemoryRanker().Strategy);
        Assert.Equal(MemoryRankingStrategyKind.WeightedFusion, new WeightedFusionMemoryRanker().Strategy);
        Assert.Equal(MemoryRankingStrategyKind.GraphBoosted, new GraphBoostedMemoryRanker().Strategy);
    }

    [Fact]
    public void ReciprocalRankFusion_PrefersAMemoryBothTiersFoundOverOneTierTop()
    {
        var results = Tiers(
            fulltext: [Memory("top-text", 0.99), Memory("both", 0.5)],
            vector: [Memory("top-vector", 0.95), Memory("both", 0.9)]);

        var ranked = new ReciprocalRankFusionMemoryRanker().Rank(results, Policy());

        Assert.Equal("both", ranked[0].Id);
        Assert.All(ranked, result => Assert.InRange(result.Score, 0, 1));
    }

    [Fact]
    public void ReciprocalRankFusion_IgnoresTheScaleOfATier()
    {
        // The full-text scores are tiny and the vector scores large: the rank, not the number, decides.
        var results = Tiers(
            fulltext: [Memory("a", 0.001), Memory("b", 0.0001)],
            vector: [Memory("b", 0.99), Memory("a", 0.1)]);

        var ranked = new ReciprocalRankFusionMemoryRanker().Rank(results, Policy());

        // a is first in full text and second in vector, b the other way: a tie broken by the order rules, not by the scale.
        Assert.Equal(2, ranked.Count);
        Assert.Equal(ranked[0].Score, ranked[1].Score, 9);
    }

    [Fact]
    public void ReciprocalRankFusion_TheBestPossibleMemoryScoresOne()
    {
        var results = Tiers(fulltext: [Memory("x", 0.2)], vector: [Memory("x", 0.3)]);

        var ranked = new ReciprocalRankFusionMemoryRanker().Rank(results, Policy());

        Assert.Equal(1.0, Assert.Single(ranked).Score, 9);
    }

    [Fact]
    public void ReciprocalRankFusion_TierWeightsShiftTheOrder()
    {
        var results = Tiers(
            fulltext: [Memory("text-first", 0.9), Memory("vector-first", 0.1)],
            vector: [Memory("vector-first", 0.9), Memory("text-first", 0.1)]);

        var textHeavy = new ReciprocalRankFusionMemoryRanker().Rank(
            results, Policy(weights: new Dictionary<string, double> { ["fulltext"] = 1.0, ["vector"] = 0.2 }));
        var vectorHeavy = new ReciprocalRankFusionMemoryRanker().Rank(
            results, Policy(weights: new Dictionary<string, double> { ["fulltext"] = 0.2, ["vector"] = 1.0 }));

        Assert.Equal("text-first", textHeavy[0].Id);
        Assert.Equal("vector-first", vectorHeavy[0].Id);
    }

    [Fact]
    public void ReciprocalRankFusion_ATierWithWeightZeroDoesNotCount()
    {
        var results = Tiers(fulltext: [Memory("only-text", 0.9)], vector: [Memory("only-vector", 0.9)]);

        var ranked = new ReciprocalRankFusionMemoryRanker().Rank(
            results, Policy(weights: new Dictionary<string, double> { ["fulltext"] = 0, ["vector"] = 1 }));

        Assert.Equal("only-vector", ranked[0].Id);
        Assert.DoesNotContain(ranked, result => result.Id == "only-text" && result.Score > 0);
    }

    [Fact]
    public void ReciprocalRankFusion_KIsTakenFromThePolicy()
    {
        var results = Tiers(fulltext: [Memory("a", 0.9), Memory("b", 0.8)], vector: []);

        var small = new ReciprocalRankFusionMemoryRanker().Rank(results, Policy(rrfK: 1));
        var large = new ReciprocalRankFusionMemoryRanker().Rank(results, Policy(rrfK: 1000));

        // A small k separates the first from the second rank more than a large one.
        Assert.True(small[0].Score - small[1].Score > large[0].Score - large[1].Score);
    }

    [Fact]
    public void WeightedFusion_AveragesTheTierScoresWithTheDefaultWeights()
    {
        var results = Tiers(fulltext: [Memory("m", 0.5)], vector: [Memory("m", 0.9)]);

        var ranked = new WeightedFusionMemoryRanker().Rank(results, Policy());

        // (0.6 * 0.9 + 0.3 * 0.5) / (0.6 + 0.3)
        Assert.Equal((0.6 * 0.9 + 0.3 * 0.5) / 0.9, Assert.Single(ranked).Score, 9);
    }

    [Fact]
    public void WeightedFusion_KeepsAWeakTierBestMatchWeak()
    {
        // The top of a weak tier is not rescaled to 1: a 0.1 match stays well below a 0.9 match.
        var results = Tiers(fulltext: [Memory("weak", 0.1)], vector: [Memory("strong", 0.9)]);

        var ranked = new WeightedFusionMemoryRanker().Rank(results, Policy());

        Assert.Equal("strong", ranked[0].Id);
        Assert.True(ranked[0].Score > ranked[1].Score * 3);
    }

    [Fact]
    public void WeightedFusion_TierWeightsAreHonoured()
    {
        var results = Tiers(fulltext: [Memory("text", 0.9)], vector: [Memory("vector", 0.9)]);

        var textFirst = new WeightedFusionMemoryRanker().Rank(
            results, Policy(weights: new Dictionary<string, double> { ["fulltext"] = 1.0, ["vector"] = 0.1 }));
        var vectorFirst = new WeightedFusionMemoryRanker().Rank(
            results, Policy(weights: new Dictionary<string, double> { ["fulltext"] = 0.1, ["vector"] = 1.0 }));

        Assert.Equal("text", textFirst[0].Id);
        Assert.Equal("vector", vectorFirst[0].Id);
    }

    [Fact]
    public void BothFusionRankersCutToFinalTopKAndKeepOneResultPerMemory()
    {
        var results = Tiers(
            fulltext: [Memory("a", 0.9), Memory("b", 0.8), Memory("c", 0.7)],
            vector: [Memory("a", 0.9), Memory("d", 0.6)]);

        foreach (var ranker in new IMemoryResultRanker[] { new ReciprocalRankFusionMemoryRanker(), new WeightedFusionMemoryRanker() })
        {
            var ranked = ranker.Rank(results, Policy(finalTopK: 2));

            Assert.Equal(2, ranked.Count);
            Assert.Equal(ranked.Count, ranked.Select(result => result.Id).Distinct().Count());
            Assert.Equal("a", ranked[0].Id);
        }
    }

    [Fact]
    public void FusionKeepsTheReferencedChunksAndMetadataOfTheBestInstance()
    {
        var chunks = new List<ReferencedChunk> { new("chunk", "text", "doc", 0) };
        var results = Tiers(
            fulltext: [Memory("m", 0.4)],
            vector: [Memory("m", 0.9) with { ReferencedChunks = chunks, Category = "from-vector" }]);

        var ranked = new ReciprocalRankFusionMemoryRanker().Rank(results, Policy());

        var only = Assert.Single(ranked);
        Assert.Equal("from-vector", only.Category);
        Assert.Equal(chunks, only.ReferencedChunks);
    }

    [Fact]
    public void FusionOfNothingIsEmpty()
    {
        var empty = Tiers([], []);

        Assert.Empty(new ReciprocalRankFusionMemoryRanker().Rank(empty, Policy()));
        Assert.Empty(new WeightedFusionMemoryRanker().Rank(empty, Policy()));
    }
}
