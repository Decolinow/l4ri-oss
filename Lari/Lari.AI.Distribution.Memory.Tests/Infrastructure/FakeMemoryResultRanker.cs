using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;

namespace Lari.AI.Distribution.Memory.Tests.Infrastructure;

/// <summary>
/// Deterministic worker-side ranker for <c>MemoryRankInvocationHandler</c>
/// tests: merges every backend's results, applies the policy's
/// <see cref="MemoryRankingPolicy.TopKPerBackend"/> cutoff per backend, then
/// sorts by <see cref="MemorySearchResult.Score"/> descending and trims to
/// <see cref="MemoryRankingPolicy.FinalTopK"/> — no time or query
/// dependency, so tests are stable.
/// </summary>
internal sealed class FakeMemoryResultRanker : IMemoryResultRanker
{
    public MemoryRankingStrategyKind Strategy => MemoryRankingStrategyKind.ScoreMerge;

    public List<string> LastRanked { get; } = [];
    public MemoryRankingPolicy? LastPolicy { get; private set; }
    public Exception? ThrowOnRank { get; set; }

    public IReadOnlyList<MemorySearchResult> Rank(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy)
    {
        if (ThrowOnRank is not null)
        {
            throw ThrowOnRank;
        }

        LastPolicy = policy;
        LastRanked.AddRange(resultsByBackend.SelectMany(kv => kv.Value).Select(r => r.Id));

        var merged = resultsByBackend
            .SelectMany(kv => kv.Value.Take(policy.TopKPerBackend))
            .OrderByDescending(r => r.Score)
            .Take(policy.FinalTopK)
            .ToList();
        return merged;
    }
}
