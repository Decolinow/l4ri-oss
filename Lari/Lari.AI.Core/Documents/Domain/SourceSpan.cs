namespace Lari.AI.Core.Documents.Domain;

/// <summary>
/// Where a piece of an extracted document came from: a character range in the extracted text and, for formats that
/// have pages, the page. <see cref="CharStart"/> is inclusive and <see cref="CharEnd"/> exclusive, both offsets into
/// the exact string that <see cref="DocumentContent.Text"/> holds (and that is later stored as the document content).
/// </summary>
/// <param name="Page">
/// 1-based page number: a PDF page or, for a spreadsheet, the 1-based sheet index. Null for formats without pages
/// (plain text, Markdown, Word). The number is the source page, so a blank page does not shift the numbering.
/// </param>
/// <param name="CharStart">First character of the range (inclusive).</param>
/// <param name="CharEnd">End of the range (exclusive).</param>
public sealed record SourceSpan(int? Page, int CharStart, int CharEnd);
