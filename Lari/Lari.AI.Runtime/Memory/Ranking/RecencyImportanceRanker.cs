using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;

namespace Lari.AI.Runtime.Memory.Ranking;

/// <summary>
/// Ranks the best score of each memory across the tiers, then boosts it by how important and how recent the memory is:
/// <c>score * (1 + boost)</c>, kept below 1 by a smooth bend, where <c>boost = importance * ImportanceWeight + recency * (1 - ImportanceWeight)</c>.
/// <c>ImportanceWeight</c> (0 to 1) is therefore the share of the boost that comes from importance, the rest coming from recency
/// (a half-life of <c>RecencyHalfLifeHours</c>): 0 means recency only, 1 means importance only. With both a weight and a half-life
/// at 0 the score is left as it is. Importance is on the scale 1 to 5, normalised as <c>(importance - 1) / 4</c>. A boosted score up to
/// <see cref="SoftCeilingStart"/> is used as it is; above it the score bends towards 1 without reaching it, so two strongly boosted
/// memories keep their order instead of both saturating at 1.
/// </summary>
public sealed class RecencyImportanceRanker : IMemoryResultRanker
{
    /// <summary>The boosted score above which the score bends towards 1.</summary>
    public const double SoftCeilingStart = 0.9;

    /// <inheritdoc />
    public MemoryRankingStrategyKind Strategy => MemoryRankingStrategyKind.RecencyImportance;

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

        var boosted = byId.Values.Select(result =>
        {
            var boostedScore = ComputeBoostedScore(result, policy);
            // `with` keeps the referenced chunks of the memory.
            return result with { Score = boostedScore };
        });

        var limit = Math.Min(policy.FinalTopK, byId.Count);
        return boosted
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.CreatedAt)
            .ThenBy(r => r.Id, StringComparer.Ordinal)
            .Take(limit)
            .ToArray();
    }

    /// <summary>
    /// The importance of a memory on the scale 1 to 5, mapped to 0 (minor) to 1 (critical) as <c>(importance - 1) / 4</c>. A value
    /// outside the scale is clamped. It is the only place importance enters the score: the vector tier does not count it.
    /// </summary>
    public static double NormalizeImportance(int importance) => Math.Clamp((importance - 1) / 4.0, 0, 1);

    private static double ComputeBoostedScore(MemorySearchResult result, MemoryRankingPolicy policy)
    {
        if (policy.ImportanceWeight <= 0 && policy.RecencyHalfLifeHours <= 0)
            return result.Score;

        var importanceBoost = policy.ImportanceWeight > 0
            ? NormalizeImportance(result.Importance)
            : 0;

        var recencyBoost = policy.RecencyHalfLifeHours > 0 && result.CreatedAt.HasValue
            // A creation date in the future (clock skew) counts as brand new: the boost never exceeds 1.
            // A half-life: the boost is 1 for a new memory and 0.5 after RecencyHalfLifeHours (it used exp(-age / h), which is 0.37 there).
            ? Math.Pow(0.5, Math.Max(0, (DateTimeOffset.UtcNow - result.CreatedAt.Value).TotalHours) / policy.RecencyHalfLifeHours)
            : 0;

        var combinedBoost = importanceBoost * policy.ImportanceWeight
            + recencyBoost * (1 - policy.ImportanceWeight);

        // the multiplicative boost had no reclamp,
        // so a score already close to 1.0 combined with a large boost could exceed
        // 1.0 — breaking the normalized-score contract other rankers/consumers
        // (e.g. MinScore cutoffs, HybridScoringDefaults-weighted sums) assume.
        return BendBelowOne(result.Score * (1 + combinedBoost));
    }

    /// <summary>
    /// The value up to <see cref="SoftCeilingStart"/>, then an exponential approach to 1: strictly increasing, continuous at the
    /// start and always below 1. A hard clamp gave every strongly boosted memory the same score 1 and lost their order.
    /// </summary>
    internal static double BendBelowOne(double boosted)
    {
        if (boosted <= SoftCeilingStart)
        {
            return Math.Max(0, boosted);
        }

        var room = 1 - SoftCeilingStart;
        return SoftCeilingStart + (room * (1 - Math.Exp(-(boosted - SoftCeilingStart) / room)));
    }
}
