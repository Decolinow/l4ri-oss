using Lari.AI.Core.Memory.Domain;

namespace Lari.AI.Core.Memory.Ports;

/// <summary>
/// A ranking strategy: merges the per-tier result lists of one search into one ordered list. One implementation is registered per
/// <see cref="MemoryRankingStrategyKind"/>; the memory service picks the one the resolved policy names and falls back to score merge
/// (with a degradation metric) when it is not registered.
/// </summary>
public interface IMemoryResultRanker
{
    /// <summary>The strategy this ranker implements.</summary>
    MemoryRankingStrategyKind Strategy { get; }

    /// <summary>
    /// Merges the tier results into one list, best first, cut to <see cref="MemoryRankingPolicy.FinalTopK"/>. One result per memory id.
    /// Ties break by newer creation time, then by id, so the order is deterministic.
    /// </summary>
    /// <param name="resultsByBackend">Results of each searched tier, keyed by backend name; a tier that found nothing has an empty list.</param>
    /// <param name="policy">The resolved ranking policy (weights, top-K, recency and importance settings).</param>
    IReadOnlyList<MemorySearchResult> Rank(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy);

    /// <summary>
    /// Re-orders a single result list for a query, for callers that have no per-tier results. The default ranks it as one tier with a
    /// default policy (top 5) and ignores <paramref name="query"/>.
    /// </summary>
    Task<IReadOnlyList<MemorySearchResult>> RankAsync(
        IReadOnlyList<MemorySearchResult> results,
        string query,
        CancellationToken cancellationToken = default)
        => Task.FromResult(Rank(
            new Dictionary<string, IReadOnlyList<MemorySearchResult>> { ["default"] = results },
            new MemoryRankingPolicy(
                "default",
                null,
                Strategy,
                20,
                5,
                null,
                0,
                0,
                false,
                null,
                false,
                null,
                DateTimeOffset.UtcNow,
                "system",
                null)));
}

/// <summary>
/// Optional capability for rankers whose logic depends on the raw query text
/// (e.g. entity extraction for graph-aware boosting) and therefore cannot be
/// expressed through the synchronous, query-less <see cref="IMemoryResultRanker.Rank"/>
/// contract. The memory search orchestrator prefers this method, when
/// implemented, over <see cref="IMemoryResultRanker.Rank"/>.
/// </summary>
public interface IQueryAwareMemoryResultRanker : IMemoryResultRanker
{
    /// <summary>Like <see cref="IMemoryResultRanker.Rank"/>, with the query text available to the ranker.</summary>
    Task<IReadOnlyList<MemorySearchResult>> RankAsync(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy,
        string query,
        CancellationToken cancellationToken = default);
}
