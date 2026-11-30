namespace Lari.AI.Core.Documents.Domain;

/// <summary>
/// A list.
/// </summary>
/// <param name="IsOrdered">Whether the list is numbered.</param>
/// <param name="Items">The items.</param>
public sealed record ListBlock(
    bool IsOrdered,
    IReadOnlyList<string> Items) : Block
{
    /// <summary>
    /// Nesting depth of each item, parallel to <see cref="Items"/>: 0 is the top level. Null (the default) means a flat list,
    /// as every parser produced before nesting was read.
    /// </summary>
    public IReadOnlyList<int>? Levels { get; init; }

    /// <summary>
    /// Number of the first top-level item of an ordered list (default 1). A numbered list that continues after a paragraph
    /// of text keeps counting instead of starting again at 1.
    /// </summary>
    public int StartAt { get; init; } = 1;
}
