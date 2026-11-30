namespace Lari.AI.Core.Documents.Domain;

/// <summary>
/// A heading.
/// </summary>
/// <param name="Level">Heading level; 1 is the top level.</param>
/// <param name="Text">The heading text.</param>
public sealed record HeadingBlock(int Level, string Text) : Block;
