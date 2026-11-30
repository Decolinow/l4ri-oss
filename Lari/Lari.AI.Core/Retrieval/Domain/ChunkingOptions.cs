namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Chunking strategy selection plus the parameters that vary per strategy.
/// <c>SemanticBreakpointPercentile</c> only applies to
/// <see cref="ChunkingStrategyKind.SemanticSimilarity"/>.
/// </summary>
public sealed record ChunkingOptions
{
    /// <summary>
    /// How the text is split into chunks. Defaults to <see cref="ChunkingStrategyKind.MarkdownAware"/>.
    /// </summary>
    public ChunkingStrategyKind Strategy { get; init; } = ChunkingStrategyKind.MarkdownAware;
    /// <summary>Upper bound on the tokens of one chunk. Default 500; must be at least 1.</summary>
    public int MaxTokensPerChunk { get; init; } = 500;
    /// <summary>
    /// Tokens repeated at the start of the next chunk. Default 0; must be 0 or more and less than <see cref="MaxTokensPerChunk"/>.
    /// </summary>
    public int OverlapTokens { get; init; }
    /// <summary>
    /// Percentile (0 to 1) of the similarity drops that start a new chunk; only used by <see cref="ChunkingStrategyKind.SemanticSimilarity"/>. Default 0.85.
    /// </summary>
    public double SemanticBreakpointPercentile { get; init; } = 0.85;

    /// <summary>The default options.</summary>
    public static ChunkingOptions CreateDefault() => new();

    /// <summary>
    /// Throws <see cref="ArgumentOutOfRangeException"/> when <see cref="MaxTokensPerChunk"/>, <see cref="OverlapTokens"/> or <see cref="SemanticBreakpointPercentile"/> is out of range.
    /// </summary>
    public void Validate()
    {
        if (MaxTokensPerChunk < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxTokensPerChunk),
                "MaxTokensPerChunk must be at least 1.");
        }

        if (OverlapTokens < 0 || OverlapTokens >= MaxTokensPerChunk)
        {
            throw new ArgumentOutOfRangeException(
                nameof(OverlapTokens),
                "OverlapTokens must be non-negative and less than MaxTokensPerChunk.");
        }

        if (SemanticBreakpointPercentile is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(SemanticBreakpointPercentile),
                "SemanticBreakpointPercentile must be between 0 and 1.");
        }
    }
}
