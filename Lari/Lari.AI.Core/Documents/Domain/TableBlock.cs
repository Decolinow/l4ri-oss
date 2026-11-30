namespace Lari.AI.Core.Documents.Domain;

/// <summary>
/// A table.
/// </summary>
/// <param name="Headers">The header cells.</param>
/// <param name="Rows">The body rows, each a list of cells.</param>
public sealed record TableBlock(
    IReadOnlyList<string> Headers,
    IReadOnlyList<IReadOnlyList<string>> Rows) : Block;
