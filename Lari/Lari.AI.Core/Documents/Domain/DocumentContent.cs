namespace Lari.AI.Core.Documents.Domain;

/// <summary>
/// The text and attachments extracted from a document.
/// </summary>
/// <param name="Text">The extracted text.</param>
/// <param name="Attachments">Embedded files; <c>null</c> for none.</param>
/// <param name="Metadata">Document metadata such as title and author; <c>null</c> for none.</param>
public record DocumentContent(
    string Text,
    IReadOnlyList<DocumentAttachment>? Attachments = null,
    IDictionary<string, object>? Metadata = null)
{
    /// <summary>
    /// Page spans over <see cref="Text"/>: contiguous, ordered ranges that each belong to one page (PDF page, spreadsheet
    /// sheet). Null for formats without pages. A host that stores the text keeps the spans with it, so ingestion can
    /// record the page of every chunk.
    /// </summary>
    public IReadOnlyList<SourceSpan>? PageSpans { get; init; }
}
