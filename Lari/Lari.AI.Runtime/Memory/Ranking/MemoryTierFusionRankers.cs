using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;

namespace Lari.AI.Runtime.Memory.Ranking;

/// <summary>What the tier-aware rankers share: one result per memory id (the instance with the best tier score) and the tier weights.</summary>
internal static class MemoryTierFusion
{
    /// <summary>Tiers present in <paramref name="resultsByBackend"/> with at least one result, each ordered best first.</summary>
    public static List<(string Tier, List<MemorySearchResult> Results)> OrderedTiers(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend)
        => resultsByBackend
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (
                Tier: pair.Key,
                Results: pair.Value
                    .OrderByDescending(result => result.Score)
                    .ThenBy(result => result.Id, StringComparer.Ordinal)
                    .ToList()))
            .ToList();

    public static double Weight(
        MemoryRankingPolicy policy,
        string tier,
        IReadOnlyDictionary<string, double> defaults)
    {
        if (policy.TierWeights is { } configured && configured.TryGetValue(tier, out var value))
        {
            return value;
        }

        return defaults.TryGetValue(tier, out var fallback) ? fallback : 1.0;
    }

    public static IReadOnlyList<MemorySearchResult> Finish(
        Dictionary<string, (MemorySearchResult Result, double Score)> fused,
        MemoryRankingPolicy policy)
        => fused.Values
            .Select(entry => entry.Result with { Score = Math.Clamp(entry.Score, 0, 1) })
            .OrderByDescending(result => result.Score)
            .ThenByDescending(result => result.CreatedAt)
            .ThenBy(result => result.Id, StringComparer.Ordinal)
            .Take(Math.Max(1, Math.Min(policy.FinalTopK, fused.Count)))
            .ToArray();

    /// <summary>The first instance of a memory is kept, upgraded to the one a better tier score came from so its content and metadata match.</summary>
    public static void Add(
        Dictionary<string, (MemorySearchResult Result, double Score)> fused,
        MemorySearchResult result,
        double contribution)
    {
        if (fused.TryGetValue(result.Id, out var existing))
        {
            var best = result.Score > existing.Result.Score ? result : existing.Result;
            fused[result.Id] = (best, existing.Score + contribution);
        }
        else
        {
            fused[result.Id] = (result, contribution);
        }
    }
}

/// <summary>
/// Reciprocal rank fusion across the memory tiers: a memory scores the sum over the tiers that found it of
/// <c>weight / (k + rank)</c> (rank from 1, <c>k</c> is <c>RrfK</c>, 60 by default, the weights are the policy tier weights, 1 by default).
/// It uses the position in each tier and not the tier's score, so tiers whose scores are not comparable are merged fairly. The returned
/// score is divided by the best score a memory could reach (first in every searched tier), so it stays between 0 and 1.
/// </summary>
public sealed class ReciprocalRankFusionMemoryRanker : IMemoryResultRanker
{
    private static readonly IReadOnlyDictionary<string, double> NoDefaults = new Dictionary<string, double>();

    /// <inheritdoc />
    public MemoryRankingStrategyKind Strategy => MemoryRankingStrategyKind.ReciprocalRankFusion;

    /// <inheritdoc />
    public IReadOnlyList<MemorySearchResult> Rank(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy)
    {
        var k = policy.RrfK is { } configured && configured >= 1 ? configured : MemoryRetrievalLimits.DefaultRrfK;
        var fused = new Dictionary<string, (MemorySearchResult Result, double Score)>(StringComparer.Ordinal);
        var maximum = 0.0;
        foreach (var (tier, results) in MemoryTierFusion.OrderedTiers(resultsByBackend))
        {
            var weight = MemoryTierFusion.Weight(policy, tier, NoDefaults);
            if (weight <= 0 || results.Count == 0)
            {
                continue;
            }

            maximum += weight / (k + 1.0);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var rank = 0;
            foreach (var result in results)
            {
                if (!seen.Add(result.Id))
                {
                    continue;
                }

                rank++;
                MemoryTierFusion.Add(fused, result, weight / (k + rank));
            }
        }

        if (maximum > 0)
        {
            foreach (var id in fused.Keys.ToArray())
            {
                var (result, score) = fused[id];
                fused[id] = (result, score / maximum);
            }
        }

        return MemoryTierFusion.Finish(fused, policy);
    }
}

/// <summary>
/// Weighted fusion across the memory tiers: a memory scores the weighted average of its score in each searched tier (0 in a tier that did
/// not find it), with the policy tier weights (vector 0.6, full text 0.3, graph 0.1 by default). Every tier reports a score between 0 and 1,
/// so the scores are averaged as they are: the weights, not a rescaling of each tier's best result to 1, are what balances the tiers, and a
/// tier whose best match is weak stays weak.
/// </summary>
public sealed class WeightedFusionMemoryRanker : IMemoryResultRanker
{
    /// <inheritdoc />
    public MemoryRankingStrategyKind Strategy => MemoryRankingStrategyKind.WeightedFusion;

    /// <inheritdoc />
    public IReadOnlyList<MemorySearchResult> Rank(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy)
    {
        var fused = new Dictionary<string, (MemorySearchResult Result, double Score)>(StringComparer.Ordinal);
        var totalWeight = 0.0;
        foreach (var (tier, results) in MemoryTierFusion.OrderedTiers(resultsByBackend))
        {
            var weight = MemoryTierFusion.Weight(policy, tier, MemoryRetrievalLimits.DefaultWeightedFusionWeights);
            if (weight <= 0)
            {
                continue;
            }

            totalWeight += weight;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var result in results)
            {
                if (!seen.Add(result.Id))
                {
                    continue;
                }

                var score = double.IsFinite(result.Score) ? Math.Clamp(result.Score, 0, 1) : 0;
                MemoryTierFusion.Add(fused, result, weight * score);
            }
        }

        if (totalWeight > 0)
        {
            foreach (var id in fused.Keys.ToArray())
            {
                var (result, score) = fused[id];
                fused[id] = (result, score / totalWeight);
            }
        }

        return MemoryTierFusion.Finish(fused, policy);
    }
}

/// <summary>
/// The base ranking of the <see cref="MemoryRankingStrategyKind.GraphBoosted"/> strategy: the best score per memory, like
/// <see cref="ScoreMergeRanker"/>. The boost itself is applied by the memory service from the memory graph recall, which needs the user and
/// the query that a ranker does not see.
/// </summary>
public sealed class GraphBoostedMemoryRanker : IMemoryResultRanker
{
    private readonly ScoreMergeRanker _baseRanker = new();

    /// <inheritdoc />
    public MemoryRankingStrategyKind Strategy => MemoryRankingStrategyKind.GraphBoosted;

    /// <inheritdoc />
    public IReadOnlyList<MemorySearchResult> Rank(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy)
        => _baseRanker.Rank(resultsByBackend, policy);
}
