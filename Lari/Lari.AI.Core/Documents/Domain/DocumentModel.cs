namespace Lari.AI.Core.Documents.Domain;

/// <summary>
/// A document as a sequence of blocks.
/// </summary>
/// <param name="Blocks">The blocks in reading order.</param>
/// <param name="Attachments">Embedded files; <c>null</c> for none.</param>
/// <param name="Metadata">Document metadata; <c>null</c> for none.</param>
public sealed record DocumentModel(
    IReadOnlyList<Block> Blocks,
    IReadOnlyList<DocumentAttachment>? Attachments = null,
    IDictionary<string, object>? Metadata = null);
