using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.AI;

namespace Lari.AI.Documents.Chunking;

/// <summary>
/// Maps <see cref="ChunkingOptions.Strategy"/> to a concrete
/// <see cref="ITextChunker"/>. The semantic strategy is only available when an
/// embedding generator is configured; otherwise it is rejected with a
/// clear <see cref="NotSupportedException"/> so callers can fall back.
/// </summary>
public sealed class DefaultChunkerFactory : IChunkerFactory
{
    private readonly IEmbeddingGenerator<string, Embedding<float>>? _embeddingGenerator;
    private readonly IEmbeddingUsageTracker? _usageTracker;
    private readonly IModelCallUsageRecorder? _budgetGate;

    /// <summary>Creates the factory with the optional services the semantic chunker needs.</summary>
    /// <param name="embeddingGenerator">Embedding generator for <see cref="ChunkingStrategyKind.SemanticSimilarity"/>; when <see langword="null"/> that strategy is rejected.</param>
    /// <param name="usageTracker">Tracker that receives the embedding usage of the semantic chunker; <see langword="null"/> disables usage reporting.</param>
    /// <param name="budgetGate">Holds each embedding request of the semantic chunker against the budgets before it is made; <see langword="null"/> skips the check.</param>
    public DefaultChunkerFactory(
        IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator = null,
        IEmbeddingUsageTracker? usageTracker = null,
        IModelCallUsageRecorder? budgetGate = null)
    {
        _budgetGate = budgetGate;
        _embeddingGenerator = embeddingGenerator;
        _usageTracker = usageTracker;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Validates <paramref name="options"/> first (<see cref="ChunkingOptions.Validate"/>). <see cref="ChunkingStrategyKind.SemanticSimilarity"/> returns a
    /// <see cref="SemanticSimilarityChunker"/> built with <see cref="ChunkingOptions.SemanticBreakpointPercentile"/>; every other value, including the
    /// legacy <c>RecursiveCharacter</c>, returns a <see cref="MarkdownAwareChunker"/>. The chunk size and overlap of the options are not applied here: they
    /// are arguments of <see cref="ITextChunker.ChunkAsync"/>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">The semantic strategy is requested and no embedding generator was given.</exception>
    public ITextChunker Create(ChunkingOptions options, string? tenantId = null)
        => Create(options, tenantId, null, null);

    /// <inheritdoc/>
    /// <remarks>As <see cref="Create(ChunkingOptions, string?)"/>; the semantic chunker embeds with <paramref name="embeddingGenerator"/> when one is given.</remarks>
    public ITextChunker Create(
        ChunkingOptions options,
        string? tenantId,
        IEmbeddingGenerator<string, Embedding<float>>? embeddingGenerator,
        string? embeddingModuleName)
    {
        embeddingGenerator ??= _embeddingGenerator;
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();

        return options.Strategy switch
        {
            ChunkingStrategyKind.SemanticSimilarity when embeddingGenerator is not null =>
                new SemanticSimilarityChunker(
                    embeddingGenerator,
                    options.SemanticBreakpointPercentile,
                    _usageTracker,
                    tenantId,
                    embeddingModuleName,
                    _budgetGate),
            ChunkingStrategyKind.SemanticSimilarity =>
                throw new NotSupportedException(
                    "SemanticSimilarity chunking requires an embedding generator."),
            // RecursiveCharacter is a legacy value kept so stored collection settings still load; it resolves to the
            // Markdown-aware chunker.
            _ => new MarkdownAwareChunker()
        };
    }
}
