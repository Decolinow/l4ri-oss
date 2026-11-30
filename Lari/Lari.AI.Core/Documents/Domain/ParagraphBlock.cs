namespace Lari.AI.Core.Documents.Domain;

/// <summary>
/// A paragraph of text.
/// </summary>
/// <param name="Text">The paragraph text.</param>
public sealed record ParagraphBlock(string Text) : Block;
