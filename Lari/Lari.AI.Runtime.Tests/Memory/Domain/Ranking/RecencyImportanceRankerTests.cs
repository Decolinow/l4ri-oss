using Lari.AI.Core.Memory.Domain;
using Lari.AI.Runtime.Memory.Ranking;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain.Ranking;

/// <summary>
/// the multiplicative recency/importance boost
/// (score * (1 + boost)) had no reclamp, so a high base score combined with a
/// large boost could exceed 1.0, breaking the normalized-score contract other
/// rankers/consumers assume.
/// </summary>
public sealed class RecencyImportanceRankerTests
{
    [Fact]
    public void Rank_HighScoreWithLargeBoost_ClampsToOne()
    {
        var ranker = new RecencyImportanceRanker();
        var resultsByBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] =
            [
                new MemorySearchResult(
                    "mem-1", "content", 0.95, "session-1", "category-1",
                    Importance: 10, "reason", DateTimeOffset.UtcNow)
            ]
        };
        var policy = MemoryRankingPolicy.CreateDefault("tenant-1") with
        {
            ImportanceWeight = 1.0,
            RecencyHalfLifeHours = 24,
            FinalTopK = 5
        };

        var ranked = ranker.Rank(resultsByBackend, policy);

        var single = Assert.Single(ranked);
        Assert.True(single.Score <= 1.0);
    }

    [Fact]
    public void Rank_NoBoostConfigured_ReturnsOriginalScoreUnchanged()
    {
        var ranker = new RecencyImportanceRanker();
        var resultsByBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] = [new MemorySearchResult("mem-1", "content", 0.5, "session-1", "category-1", 3, "reason", DateTimeOffset.UtcNow)]
        };
        var policy = MemoryRankingPolicy.CreateDefault("tenant-1") with
        {
            ImportanceWeight = 0,
            RecencyHalfLifeHours = 0,
            FinalTopK = 5
        };

        var ranked = ranker.Rank(resultsByBackend, policy);

        Assert.Equal(0.5, Assert.Single(ranked).Score);
    }

    [Fact]
    public void Rank_ImportanceIsNormalisedOverTheScaleOneToFive()
    {
        Assert.Equal(0.0, RecencyImportanceRanker.NormalizeImportance(1));
        Assert.Equal(0.5, RecencyImportanceRanker.NormalizeImportance(3));
        Assert.Equal(1.0, RecencyImportanceRanker.NormalizeImportance(5));
        Assert.Equal(1.0, RecencyImportanceRanker.NormalizeImportance(10));
        Assert.Equal(0.0, RecencyImportanceRanker.NormalizeImportance(0));

        var ranker = new RecencyImportanceRanker();
        MemorySearchResult Memory(string id, int importance)
            => new(id, "content", 0.4, "s", "c", importance, "r", DateTimeOffset.UtcNow);
        var ranked = ranker.Rank(
            new Dictionary<string, IReadOnlyList<MemorySearchResult>>
            {
                ["fulltext"] = [Memory("minor", 1), Memory("middle", 3), Memory("critical", 5)]
            },
            MemoryRankingPolicy.CreateDefault("t") with { ImportanceWeight = 1.0, FinalTopK = 5 });

        Assert.Equal(["critical", "middle", "minor"], ranked.Select(r => r.Id));
        Assert.Equal(0.4, ranked[2].Score, precision: 6);          // importance 1: no boost
        Assert.Equal(0.6, ranked[1].Score, precision: 6);          // importance 3: +50%
        Assert.Equal(0.8, ranked[0].Score, precision: 6);          // importance 5: +100%
    }

    [Fact]
    public void Rank_ImportanceWeightIsTheShareOfTheBoostThatComesFromImportance()
    {
        var ranker = new RecencyImportanceRanker();
        var old = DateTimeOffset.UtcNow.AddHours(-1000);   // recency boost ~0
        var results = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] = [new MemorySearchResult("m", "content", 0.4, "s", "c", 5, "r", old)]
        };

        var importanceOnly = ranker.Rank(results, MemoryRankingPolicy.CreateDefault("t") with { ImportanceWeight = 1.0, RecencyHalfLifeHours = 1, FinalTopK = 5 });
        var half = ranker.Rank(results, MemoryRankingPolicy.CreateDefault("t") with { ImportanceWeight = 0.5, RecencyHalfLifeHours = 1, FinalTopK = 5 });
        var recencyOnly = ranker.Rank(results, MemoryRankingPolicy.CreateDefault("t") with { ImportanceWeight = 0.0, RecencyHalfLifeHours = 1, FinalTopK = 5 });

        Assert.Equal(0.8, importanceOnly[0].Score, precision: 6);
        Assert.Equal(0.6, half[0].Score, precision: 6);
        Assert.Equal(0.4, recencyOnly[0].Score, precision: 3);
    }
}
