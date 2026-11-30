namespace Lari.AI.Core.Documents.Domain;

/// <summary>
/// A block of source code.
/// </summary>
/// <param name="Language">Language name; may be empty.</param>
/// <param name="Code">The code text.</param>
public sealed record CodeBlock(string Language, string Code) : Block;
