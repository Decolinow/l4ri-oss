namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>The way the ranked lists of several retrieval strategies are merged into one.</summary>
public enum FusionStrategyKind
{
    /// <summary>Reciprocal rank fusion: combines the ranks of each list.</summary>
    ReciprocalRankFusion,
    /// <summary>A weighted sum of the scores of each list.</summary>
    WeightedLinear,

    /// <summary>
    /// Opt-in blend of vector and graph candidates: per-source min-max normalization, weighted sum, and an agreement bonus for
    /// chunks found by both. The graph source runs under a latency budget and falls back to vector-only. Replaces the
    /// graph-neighbourhood re-scoring of vector results.
    /// </summary>
    GraphVector
}
