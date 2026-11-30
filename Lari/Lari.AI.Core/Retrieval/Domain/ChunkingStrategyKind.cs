namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>The way a text is split into chunks.</summary>
public enum ChunkingStrategyKind
{
    /// <summary>Splits along Markdown structure (headings, blocks), then by size.</summary>
    MarkdownAware,
    /// <summary>Splits where the similarity between neighbouring sentences drops, then by size.</summary>
    SemanticSimilarity,
    /// <summary>Legacy value kept so stored settings still load; it now selects the Markdown-aware chunker.</summary>
    RecursiveCharacter
}
