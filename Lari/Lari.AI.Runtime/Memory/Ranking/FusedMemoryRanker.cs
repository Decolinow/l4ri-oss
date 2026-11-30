using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;

namespace Lari.AI.Runtime.Memory.Ranking;

/// <summary>
/// Cross-tier fusion ranker that adapts memory results to the shared fusion strategies of retrieval.
/// Maps <see cref="MemorySearchResult"/> to the <see cref="RankedResult"/> shape,
/// calls the shared <see cref="IFusionStrategy"/>, and maps back to <see cref="MemorySearchResult"/>.
/// </summary>
public sealed class FusedMemoryRanker : IMemoryResultRanker
{
    private readonly IFusionStrategy _fusion;

    /// <inheritdoc />
    public MemoryRankingStrategyKind Strategy => MemoryRankingStrategyKind.WeightedFusion;

    /// <summary>Name of the ranker.</summary>
    public string Name => "FusedMemoryRanker";

    /// <summary>Creates the ranker over the fusion strategy.</summary>
    public FusedMemoryRanker(IFusionStrategy fusion)
    {
        _fusion = fusion;
    }

    /// <inheritdoc />
    public IReadOnlyList<MemorySearchResult> Rank(
        IReadOnlyDictionary<string, IReadOnlyList<MemorySearchResult>> resultsByBackend,
        MemoryRankingPolicy policy)
    {
        // Map MemorySearchResult to RankedResult for G8 fusion
        var rankedByBackend = resultsByBackend.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<RankedResult>)kvp.Value
                .Select(r => new RankedResult(r.Id, r.Content, r.Score, kvp.Key,
                    new Dictionary<string, object>
                    {
                        ["sessionId"] = r.SessionId,
                        ["category"] = r.Category,
                        ["importance"] = r.Importance,
                        ["createdAt"] = r.CreatedAt?.ToString("o") ?? "",
                        ["reason"] = r.Reason ?? ""
                    }))
                .ToArray());

        // Call G8 fusion strategy
        var fused = _fusion.Fuse(rankedByBackend, policy.FinalTopK);

        // Map back to MemorySearchResult
        return fused.Select(r =>
        {
            var metadata = r.Metadata as IReadOnlyDictionary<string, object>;
            return new MemorySearchResult(
                r.Id, r.Content, r.Score,
                metadata?.GetValueOrDefault("sessionId") as string ?? "",
                metadata?.GetValueOrDefault("category") as string ?? "",
                metadata?.GetValueOrDefault("importance") is int imp ? imp : 0,
                metadata?.GetValueOrDefault("reason") as string ?? r.Strategy,
                metadata?.GetValueOrDefault("createdAt") is string s && DateTimeOffset.TryParse(s, out var d) ? d : null
            );
        }).ToArray();
    }
}
