using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;

namespace Lari.AI.Runtime.Memory.Ranking;

/// <summary>
/// The ranking strategy a search would run for a requested one on this host: the same answer the search gives, without a search.
/// <see cref="DegradedReason"/> is <c>graph_recall_disabled</c> (GraphBoosted needs the memory graph recall, which is off) or
/// <c>ranker_not_registered</c> (the host has no ranker for the strategy), and null when the strategy runs as asked.
/// </summary>
public sealed record MemoryRankingResolution(
    MemoryRankingStrategyKind Requested,
    MemoryRankingStrategyKind Resolved,
    string? DegradedReason)
{
    /// <summary>Whether the resolved strategy differs from the requested one.</summary>
    public bool Degraded => DegradedReason is not null;

    /// <summary>
    /// Resolves the strategy the host can run: the requested one, or a degraded one with the reason.
    /// </summary>
    public static MemoryRankingResolution Resolve(
        MemoryRankingStrategyKind requested,
        IReadOnlyList<IMemoryResultRanker> rankers,
        bool graphRecallEnabled)
    {
        // No ranker registered at all: the service falls back to the plain score merge.
        if (rankers.Count == 0)
        {
            return requested == MemoryRankingStrategyKind.ScoreMerge
                ? new MemoryRankingResolution(requested, requested, null)
                : new MemoryRankingResolution(requested, MemoryRankingStrategyKind.ScoreMerge, "ranker_not_registered");
        }

        var (ranker, degradedFrom) = MemoryRankingStrategyDegradation.ResolveWithDiagnostics(requested, rankers);
        if (ranker.Strategy == MemoryRankingStrategyKind.GraphBoosted && !graphRecallEnabled)
        {
            return new MemoryRankingResolution(requested, MemoryRankingStrategyKind.ScoreMerge, "graph_recall_disabled");
        }

        return degradedFrom is null
            ? new MemoryRankingResolution(requested, ranker.Strategy, null)
            : new MemoryRankingResolution(requested, ranker.Strategy, "ranker_not_registered");
    }
}
