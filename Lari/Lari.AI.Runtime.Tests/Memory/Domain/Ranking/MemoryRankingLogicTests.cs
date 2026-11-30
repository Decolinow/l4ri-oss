using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Ranking;
using Xunit;

namespace Lari.AI.Runtime.Tests.Memory.Domain.Ranking;

/// <summary>Logic checks of the memory rankers: ordering before the top-k cut, kept data, bounded boosts and the policy store.</summary>
public sealed class MemoryRankingLogicTests
{
    private static MemorySearchResult Memory(string id, double score, DateTimeOffset? createdAt = null, int importance = 3, IReadOnlyList<ReferencedChunk>? chunks = null)
        => new(id, $"content {id}", score, "session", "category", importance, "reason", createdAt, chunks);

    private static MemoryRankingPolicy Policy(int finalTopK = 5, double halfLifeHours = 0, double importanceWeight = 0)
        => MemoryRankingPolicy.CreateDefault("tenant-a") with { FinalTopK = finalTopK, RecencyHalfLifeHours = halfLifeHours, ImportanceWeight = importanceWeight };

    [Fact]
    public void GraphBoostedBaseRanking_CutsTheBestResultsNotTheFirstBackend()
    {
        var byBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] = [Memory("weak", 0.2)],
            ["vector"] = [Memory("strong", 0.9)]
        };

        var ranked = new GraphBoostedMemoryRanker().Rank(byBackend, Policy(finalTopK: 1));

        Assert.Equal("strong", Assert.Single(ranked).Id);
    }

    [Fact]
    public void RecencyImportance_KeepsTheReferencedChunksOfTheMemory()
    {
        var chunks = new List<ReferencedChunk> { new("chunk-1", "text", "doc-1", 0) };
        var byBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>> { ["fulltext"] = [Memory("a", 0.5, DateTimeOffset.UtcNow, chunks: chunks)] };

        var ranked = new RecencyImportanceRanker().Rank(byBackend, Policy(importanceWeight: 0.5, halfLifeHours: 24));

        Assert.Equal(chunks, Assert.Single(ranked).ReferencedChunks);
    }

    [Fact]
    public void RecencyImportance_ADateInTheFutureGetsNoMoreThanTheBoostOfANewMemory()
    {
        var now = DateTimeOffset.UtcNow;
        var byBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] = [Memory("future", 0.4, now.AddDays(30)), Memory("now", 0.4, now)]
        };

        var ranked = new RecencyImportanceRanker().Rank(byBackend, Policy(halfLifeHours: 24));

        // Both are "new": score * (1 + 1) = 0.8 at most (the age of "now" is a few milliseconds).
        Assert.All(ranked, result => Assert.InRange(result.Score, 0.79, 0.8 + 1e-9));
    }

    [Fact]
    public void RecencyImportance_NewerMemoryOutranksAnOlderOneWithTheSameScore()
    {
        var now = DateTimeOffset.UtcNow;
        var byBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] = [Memory("old", 0.4, now.AddDays(-10)), Memory("new", 0.4, now.AddHours(-1))]
        };

        var ranked = new RecencyImportanceRanker().Rank(byBackend, Policy(halfLifeHours: 48));

        Assert.Equal(["new", "old"], ranked.Select(result => result.Id));
    }

    [Theory]
    [InlineData(0, 0.8)]
    [InlineData(24, 0.6)]
    [InlineData(48, 0.5)]
    public void RecencyImportance_TheRecencyBoostHalvesEveryHalfLife(double ageHours, double expectedScore)
    {
        var createdAt = DateTimeOffset.UtcNow.AddHours(-ageHours);
        var byBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>> { ["fulltext"] = [Memory("a", 0.4, createdAt)] };

        var ranked = new RecencyImportanceRanker().Rank(byBackend, Policy(halfLifeHours: 24));

        // score * (1 + 0.5^(age / half-life)): 0.4 * 2, 0.4 * 1.5, 0.4 * 1.25.
        Assert.Equal(expectedScore, Assert.Single(ranked).Score, 2);
    }

    [Fact]
    public void RecencyImportance_ImportanceOnlyBoost_OrdersByImportanceAndStaysWithinOne()
    {
        var byBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] = [Memory("low", 0.5, importance: 1), Memory("high", 0.5, importance: 5)]
        };

        var ranked = new RecencyImportanceRanker().Rank(byBackend, Policy(importanceWeight: 1));

        Assert.Equal(["high", "low"], ranked.Select(result => result.Id));
        Assert.All(ranked, result => Assert.InRange(result.Score, 0, 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void ScoreMerge_AFinalTopKBelowOneReturnsNothingAndDoesNotThrow(int finalTopK)
    {
        var byBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>> { ["fulltext"] = [Memory("a", 0.5)] };

        Assert.Empty(new ScoreMergeRanker().Rank(byBackend, Policy(finalTopK)));
    }

    [Fact]
    public void ScoreMerge_KeepsTheBestScorePerMemoryAcrossBackendsAndNoDuplicates()
    {
        var byBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] = [Memory("a", 0.3), Memory("b", 0.6)],
            ["vector"] = [Memory("a", 0.9)]
        };

        var ranked = new ScoreMergeRanker().Rank(byBackend, Policy());

        Assert.Equal(["a", "b"], ranked.Select(result => result.Id));
        Assert.Equal(0.9, ranked[0].Score);
    }

    [Fact]
    public void ScoreMerge_EmptyInputsGiveAnEmptyList()
    {
        Assert.Empty(new ScoreMergeRanker().Rank(new Dictionary<string, IReadOnlyList<MemorySearchResult>>(), Policy()));
        Assert.Empty(new ScoreMergeRanker().Rank(new Dictionary<string, IReadOnlyList<MemorySearchResult>> { ["fulltext"] = [] }, Policy()));
    }

    [Fact]
    public void ScoreMerge_EqualScoresComeBackNewestFirstWhateverTheOrderTheBackendsAnswered()
    {
        var now = DateTimeOffset.UtcNow;
        var stale = Memory("a-stale", 0.5, now.AddMinutes(-2));
        var fresh = Memory("b-fresh", 0.5, now);
        var other = Memory("c-other", 0.7, now.AddMinutes(-9));

        foreach (var order in new[] { new[] { stale, fresh, other }, new[] { other, fresh, stale }, new[] { fresh, other, stale } })
        {
            var byBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>> { ["fulltext"] = order[..2], ["vector"] = order[2..] };
            Assert.Equal(["c-other", "b-fresh", "a-stale"], new ScoreMergeRanker().Rank(byBackend, Policy()).Select(result => result.Id));
        }
    }

    [Fact]
    public void ScoreMerge_EqualScoresWithoutADateFallBackToTheIdAndTheCapKeepsTheHeadOfTheLongerList()
    {
        var byBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] = [Memory("m-2", 0.4), Memory("m-1", 0.4)],
            ["vector"] = [Memory("m-3", 0.4), Memory("m-0", 0.9)]
        };

        var five = new ScoreMergeRanker().Rank(byBackend, Policy(finalTopK: 5)).Select(result => result.Id).ToArray();
        var two = new ScoreMergeRanker().Rank(byBackend, Policy(finalTopK: 2)).Select(result => result.Id).ToArray();

        Assert.Equal(["m-0", "m-1", "m-2", "m-3"], five);
        Assert.Equal(five[..2], two);
    }

    [Fact]
    public void RecencyImportance_EqualBoostedScoresComeBackNewestFirst()
    {
        var now = DateTimeOffset.UtcNow;
        var byBackend = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["fulltext"] = [Memory("old", 0.5, now.AddMinutes(-5)), Memory("new", 0.5, now)]
        };

        // No recency and no importance weight: the score is unchanged, so the two tie and the newer memory wins.
        Assert.Equal(["new", "old"], new RecencyImportanceRanker().Rank(byBackend, Policy()).Select(result => result.Id));
    }

    [Fact]
    public async Task InMemoryRankingPolicyStore_ReadingTheDefaultDoesNotStoreIt()
    {
        var store = new InMemoryMemoryRankingPolicyStore();
        var first = await store.GetAsync("tenant-a", null, TestContext.Current.CancellationToken);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var second = await store.GetAsync("tenant-a", null, TestContext.Current.CancellationToken);

        // A stored default would be returned again unchanged: a default that is not stored is built again on each read.
        Assert.NotEqual(first.UpdatedAt, second.UpdatedAt);
    }

    [Fact]
    public async Task InMemoryRankingPolicyStore_AgentOverrideWinsAndTheTenantPolicyIsTheFallbackOfOtherAgents()
    {
        var store = new InMemoryMemoryRankingPolicyStore();
        var agentA = new Lari.AI.Core.Agents.Domain.AgentId(Guid.CreateVersion7());
        var agentB = new Lari.AI.Core.Agents.Domain.AgentId(Guid.CreateVersion7());
        await store.UpsertAsync(MemoryRankingPolicy.CreateDefault("Tenant-A") with { FinalTopK = 9 }, TestContext.Current.CancellationToken);
        await store.UpsertAsync(MemoryRankingPolicy.CreateDefault("Tenant-A") with { AgentId = agentA, FinalTopK = 2 }, TestContext.Current.CancellationToken);

        Assert.Equal(2, (await store.GetAsync(" tenant-a ", agentA, TestContext.Current.CancellationToken)).FinalTopK);
        Assert.Equal(9, (await store.GetAsync("tenant-a", agentB, TestContext.Current.CancellationToken)).FinalTopK);
        Assert.Equal(9, (await store.GetAsync("TENANT-A", null, TestContext.Current.CancellationToken)).FinalTopK);
        Assert.Equal(5, (await store.GetAsync("tenant-b", agentA, TestContext.Current.CancellationToken)).FinalTopK);
    }
}
