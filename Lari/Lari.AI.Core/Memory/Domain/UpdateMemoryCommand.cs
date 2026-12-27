namespace Lari.AI.Core.Memory.Domain;

/// <summary>A correction of a stored memory. The id and the owner stay; a field left null keeps the stored value.</summary>
/// <param name="Content">The new text. Required, at most 4000 characters.</param>
/// <param name="Category">A new label, at most 64 characters.</param>
/// <param name="Importance">A new importance from 1 to 5.</param>
/// <param name="Reason">A new reason, at most 500 characters.</param>
/// <param name="Tags">New tags, replacing the stored ones; an empty list removes them.</param>
public sealed record UpdateMemoryCommand(
    string Content,
    string? Category = null,
    int? Importance = null,
    string? Reason = null,
    IReadOnlyList<string>? Tags = null);
