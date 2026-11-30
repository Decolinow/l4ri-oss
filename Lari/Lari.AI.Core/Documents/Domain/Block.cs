namespace Lari.AI.Core.Documents.Domain;

/// <summary>
/// A block of a structured document. Each block can carry where it came from in the extracted text.
/// </summary>
public abstract record Block
{
    /// <summary>
    /// Where the block came from in the extracted text (character range, and the page where the format has pages).
    /// Set by the parsers; null for a block built by hand.
    /// </summary>
    public SourceSpan? Location { get; init; }
}
