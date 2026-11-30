namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Default weights for combining a vector/semantic signal with one or two
/// secondary signals into a single hybrid score. Shared by
/// <c>WeightedLinearFusion</c>'s default backend weights (vector/keyword/graph)
/// and <c>DefaultRagService.CalculateEnrichedScore</c>'s per-result scoring
/// (vector/importance/lexical) so the two call sites cannot silently drift
/// apart, since both previously hardcoded the same 0.75/0.15/0.10 split
/// independently.
///
/// These are starting-point defaults, not a value calibrated against a
/// retrieval-quality benchmark. Callers that have config-driven weights
/// (e.g. <c>HybridSearchConfig</c>) should prefer those over these constants.
/// </summary>
public static class HybridScoringDefaults
{
    /// <summary>Weight for the vector/semantic similarity signal.</summary>
    public const double VectorWeight = 0.75;

    /// <summary>Weight for the secondary signal (RAG: metadata importance; fusion: keyword backend).</summary>
    public const double SecondaryWeight = 0.15;

    /// <summary>Weight for the tertiary signal (RAG: lexical/heading match; fusion: graph backend).</summary>
    public const double TertiaryWeight = 0.10;
}
