using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;

namespace Lari.AI.Runtime.Memory.Ranking;

internal static class MemoryRankingStrategyDegradation
{
    private static readonly MemoryRankingStrategyKind[] DegradeOrder =
    [
        MemoryRankingStrategyKind.GraphBoosted,
        MemoryRankingStrategyKind.ReciprocalRankFusion,
        MemoryRankingStrategyKind.WeightedFusion,
        MemoryRankingStrategyKind.RecencyImportance,
        MemoryRankingStrategyKind.ScoreMerge
    ];

    public static IMemoryResultRanker Resolve(
        MemoryRankingStrategyKind requested,
        IReadOnlyList<IMemoryResultRanker> availableRankers)
        => ResolveWithDiagnostics(requested, availableRankers).Ranker;

    /// <summary>
    /// <see cref="Resolve"/> used to degrade to an
    /// available strategy with no way for the caller to know it happened — a DI
    /// misconfiguration (e.g. forgetting to register the graph ranker) silently
    /// changed ranking behavior with no signal an operator could act on. This
    /// overload also reports whether a degrade occurred and, if so, from/to which
    /// strategy, so the caller can log it.
    /// </summary>
    public static (IMemoryResultRanker Ranker, MemoryRankingStrategyKind? DegradedFrom) ResolveWithDiagnostics(
        MemoryRankingStrategyKind requested,
        IReadOnlyList<IMemoryResultRanker> availableRankers)
    {
        if (availableRankers.Count == 0)
        {
            throw new InvalidOperationException(
                "At least one IMemoryResultRanker must be registered.");
        }

        var requestedIndex = Array.IndexOf(DegradeOrder, requested);
        if (requestedIndex < 0)
        {
            return (availableRankers[0], requested);
        }

        for (var i = requestedIndex; i < DegradeOrder.Length; i++)
        {
            var strategy = DegradeOrder[i];
            var ranker = availableRankers.FirstOrDefault(r => r.Strategy == strategy);
            if (ranker is not null)
            {
                return (ranker, i == requestedIndex ? null : requested);
            }
        }

        return (availableRankers[0], requested);
    }
}
