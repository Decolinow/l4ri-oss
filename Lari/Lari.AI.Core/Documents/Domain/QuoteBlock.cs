namespace Lari.AI.Core.Documents.Domain;

/// <summary>
/// A quotation.
/// </summary>
/// <param name="Text">The quoted text.</param>
public sealed record QuoteBlock(string Text) : Block;
