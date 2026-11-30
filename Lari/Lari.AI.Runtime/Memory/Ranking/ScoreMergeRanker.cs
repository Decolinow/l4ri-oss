using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;

namespace Lari.AI.Runtime.Memory.Ranking;

/// <summary>Merges the results of the backends by id, keeping the highest score of each memory.</summary>
public sealed class ScoreMergeRanker : IMemoryResultRanker
{
    /// <inheritdoc />
    public MemoryRankingStrategyKind Strategy => MemoryRankingStrategyKind.ScoreMerge;

    /// <inheritdoc />
    public IReadOnlyList<MemorySearchResult> Rank(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy)
    {
        var byId = new Dictionary<string, MemorySearchResult>();
        foreach (var (_, results) in resultsByBackend)
        {
            foreach (var result in results)
            {
                if (!byId.TryGetValue(result.Id, out var existing) || result.Score > existing.Score)
                {
                    byId[result.Id] = result;
                }
            }
        }

        var limit = Math.Min(policy.FinalTopK, byId.Count);
        return byId.Values
            .OrderByDescending(result => result.Score)
            .ThenByDescending(result => result.CreatedAt)
            .ThenBy(result => result.Id, StringComparer.Ordinal)
            .Take(limit)
            .ToArray();
    }
}
