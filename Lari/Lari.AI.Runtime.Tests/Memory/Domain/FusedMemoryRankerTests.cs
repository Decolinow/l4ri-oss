using Lari.AI.Core.Memory.Domain;
using Lari.AI.Runtime.Memory.Ranking;
using Lari.AI.Runtime.Retrieval.Fusion;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain;

/// <summary>
/// Tests for M3: Cross-tier fusion ranker that adapts memory results to shared G8 fusion strategies.
/// </summary>
public sealed class FusedMemoryRankerTests
{
    [Fact]
    public void Rank_WithWeightedFusion_CombinesResultsFromMultipleBackends()
    {
        // Arrange
        var fusion = new WeightedLinearFusion(new Dictionary<string, double>
        {
            ["fulltext"] = 0.5,
            ["vector"] = 0.5
        });
        var ranker = new FusedMemoryRanker(fusion);

        var resultsByBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] =
            [
                new MemorySearchResult("mem-1", "Full-text result 1", 0.8, "session-1", "category-1", 3, "reason-1", DateTimeOffset.UtcNow),
                new MemorySearchResult("mem-2", "Full-text result 2", 0.6, "session-1", "category-1", 3, "reason-1", DateTimeOffset.UtcNow)
            ],
            ["vector"] =
            [
                new MemorySearchResult("mem-3", "Vector result 1", 0.9, "session-1", "category-1", 3, "reason-1", DateTimeOffset.UtcNow),
                new MemorySearchResult("mem-1", "Full-text result 1", 0.7, "session-1", "category-1", 3, "reason-1", DateTimeOffset.UtcNow)
            ]
        };

        var policy = MemoryRankingPolicy.CreateDefault("tenant-1") with { FinalTopK = 3 };

        // Act
        var results = ranker.Rank(resultsByBackend, policy);

        // Assert
        Assert.NotEmpty(results);
        Assert.True(results.Count <= 3);
        // WeightedLinearFusion now min-max normalizes
        // each backend's raw scores to [0, 1] before weighting (real normalization,
        // not just a rank-position discount). The lowest-scored item within a
        // backend's own candidate list legitimately normalizes to 0 for that
        // backend's contribution, so scores are non-negative, not strictly positive.
        Assert.All(results, r => Assert.True(r.Score >= 0));
    }

    [Fact]
    public void Rank_WithReciprocalRankFusion_CombinesResultsFromMultipleBackends()
    {
        // Arrange
        var fusion = new ReciprocalRankFusion(k: 60);
        var ranker = new FusedMemoryRanker(fusion);

        var resultsByBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] =
            [
                new MemorySearchResult("mem-1", "Full-text result 1", 0.8, "session-1", "category-1", 3, "reason-1", DateTimeOffset.UtcNow),
                new MemorySearchResult("mem-2", "Full-text result 2", 0.6, "session-1", "category-1", 3, "reason-1", DateTimeOffset.UtcNow)
            ],
            ["vector"] =
            [
                new MemorySearchResult("mem-3", "Vector result 1", 0.9, "session-1", "category-1", 3, "reason-1", DateTimeOffset.UtcNow),
                new MemorySearchResult("mem-1", "Full-text result 1", 0.7, "session-1", "category-1", 3, "reason-1", DateTimeOffset.UtcNow)
            ]
        };

        var policy = MemoryRankingPolicy.CreateDefault("tenant-1") with { FinalTopK = 3 };

        // Act
        var results = ranker.Rank(resultsByBackend, policy);

        // Assert
        Assert.NotEmpty(results);
        Assert.True(results.Count <= 3);
        Assert.All(results, r => Assert.True(r.Score > 0));
    }

    [Fact]
    public void Rank_WithSingleBackend_ReturnsSameResults()
    {
        // Arrange
        var fusion = new ReciprocalRankFusion(k: 60);
        var ranker = new FusedMemoryRanker(fusion);

        var resultsByBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] =
            [
                new MemorySearchResult("mem-1", "Full-text result 1", 0.8, "session-1", "category-1", 3, "reason-1", DateTimeOffset.UtcNow),
                new MemorySearchResult("mem-2", "Full-text result 2", 0.6, "session-1", "category-1", 3, "reason-1", DateTimeOffset.UtcNow)
            ]
        };

        var policy = MemoryRankingPolicy.CreateDefault("tenant-1") with { FinalTopK = 5 };

        // Act
        var results = ranker.Rank(resultsByBackend, policy);

        // Assert
        Assert.Equal(2, results.Count);
    }

    [Fact]
    public void Rank_PreservesMetadataFromOriginalResults()
    {
        // Arrange
        var fusion = new ReciprocalRankFusion(k: 60);
        var ranker = new FusedMemoryRanker(fusion);

        var createdAt = DateTimeOffset.UtcNow;
        var resultsByBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] =
            [
                new MemorySearchResult("mem-1", "Full-text result 1", 0.8, "session-1", "category-1", 4, "reason-1", createdAt)
            ]
        };

        var policy = MemoryRankingPolicy.CreateDefault("tenant-1") with { FinalTopK = 5 };

        // Act
        var results = ranker.Rank(resultsByBackend, policy);

        // Assert
        Assert.Single(results);
        var result = results[0];
        Assert.Equal("mem-1", result.Id);
        Assert.Equal("session-1", result.SessionId);
        Assert.Equal("category-1", result.Category);
        Assert.Equal(4, result.Importance);
        Assert.Equal(createdAt, result.CreatedAt);
    }

    [Fact]
    public void TheStrategyIsWeightedFusionUnlessTheRankerIsCreatedForAnother()
    {
        var fusion = new ReciprocalRankFusion();

        Assert.Equal(MemoryRankingStrategyKind.WeightedFusion, new FusedMemoryRanker(fusion).Strategy);
        Assert.Equal(
            MemoryRankingStrategyKind.ReciprocalRankFusion,
            new FusedMemoryRanker(fusion, MemoryRankingStrategyKind.ReciprocalRankFusion).Strategy);
    }
}
