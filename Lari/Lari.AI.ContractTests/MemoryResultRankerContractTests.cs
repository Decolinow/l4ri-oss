using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Xunit;

namespace Lari.AI.ContractTests;

/// <summary>
/// Phase 3.6 (the distribution contract): behavioral
/// contract every <see cref="IMemoryResultRanker"/> implementation must
/// satisfy. Both the in-process (<c>FusedMemoryRankerContractTests</c>) and
/// distributed (<c>RemoteMemoryResultRankerContractTests</c>) subclasses run
/// every test against the same deterministic inputs, so a passing suite on
/// both proves the remote path returns identical results to the local path
/// — the whole point of distributing "compute", not "behavior"
/// (the distribution contract §1).
/// </summary>
public abstract class MemoryResultRankerContractTests
{
    protected const string TenantId = "tenant-contract";

    protected abstract IMemoryResultRanker CreateRanker();

    [Fact]
    public void Rank_EmptyInput_ReturnsEmpty()
    {
        var ranker = CreateRanker();

        var ranked = ranker.Rank(new Dictionary<string, IReadOnlyList<MemorySearchResult>>(), Policy(FinalTopK: 5));

        Assert.Empty(ranked);
    }

    [Fact]
    public void Rank_ReturnsAtMostFinalTopKResults()
    {
        var ranker = CreateRanker();
        var results = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["vector-a"] = [.. Results("a", 5, 0.9)],
            ["vector-b"] = [.. Results("b", 5, 0.7)],
            ["graph"] = [.. Results("c", 5, 0.5)],
        };

        var ranked = ranker.Rank(results, Policy(FinalTopK: 4));

        Assert.Equal(4, ranked.Count);
    }

    [Fact]
    public void Rank_ResultIdentityAndContentSurviveRanking()
    {
        var ranker = CreateRanker();
        var input = new MemorySearchResult(
            "m-1", "remembered fact", 0.9, "session-7", "factual", 4, "highly important", DateTimeOffset.UtcNow);
        var results = new Dictionary<string, IReadOnlyList<MemorySearchResult>> { ["vector-a"] = [input] };

        var ranked = ranker.Rank(results, Policy(FinalTopK: 5));

        var result = Assert.Single(ranked);
        Assert.Equal("m-1", result.Id);
        Assert.Equal("remembered fact", result.Content);
        Assert.Equal("session-7", result.SessionId);
        Assert.Equal("factual", result.Category);
    }

    [Fact]
    public void Rank_SameIdFromMultipleBackends_IsReturnedOnce()
    {
        var ranker = CreateRanker();
        var shared = new MemorySearchResult(
            "m-1", "shared fact", 0.9, "session-7", "factual", 4, "important", DateTimeOffset.UtcNow);
        var results = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["vector-a"] = [shared],
            ["vector-b"] = [shared],
        };

        var ranked = ranker.Rank(results, Policy(FinalTopK: 5));

        Assert.Single(ranked, r => r.Id == "m-1");
    }

    [Fact]
    public void Rank_IsDeterministicForTheSameInput()
    {
        var ranker = CreateRanker();
        var results = new Dictionary<string, IReadOnlyList<MemorySearchResult>>
        {
            ["vector-a"] = [.. Results("a", 3, 0.9), .. Results("b", 2, 0.2)],
            ["vector-b"] = [.. Results("c", 3, 0.8)],
        };

        var first = ranker.Rank(results, Policy(FinalTopK: 5));
        var second = ranker.Rank(results, Policy(FinalTopK: 5));

        Assert.Equal(first.Select(r => r.Id), second.Select(r => r.Id));
    }

    private static MemorySearchResult[] Results(string prefix, int count, double score)
        => Enumerable.Range(0, count)
            .Select(i => new MemorySearchResult(
                $"{prefix}-{i}", $"{prefix} content {i}", score, "session-1", "category", 3, "reason", DateTimeOffset.UtcNow))
            .ToArray();

    protected static MemoryRankingPolicy Policy(int FinalTopK)
        => MemoryRankingPolicy.CreateDefault(TenantId) with { FinalTopK = FinalTopK };
}
