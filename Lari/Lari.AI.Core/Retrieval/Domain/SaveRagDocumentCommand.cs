namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// The content of a document to add or update.
/// </summary>
/// <param name="Title">Document title.</param>
/// <param name="Description">Description; <c>null</c> for none.</param>
/// <param name="Tags">Free-form labels; <c>null</c> for none.</param>
/// <param name="Importance">Importance weight used when ranking.</param>
/// <param name="FileName">Original file name.</param>
/// <param name="ContentType">Media type of the file.</param>
/// <param name="Content">The text to index.</param>
/// <param name="FileSizeBytes">Size of the original file in bytes; <c>null</c> when unknown.</param>
/// <param name="LineCount">Number of lines of the text; <c>null</c> when unknown.</param>
/// <param name="PageSpans">Where each page lies in <paramref name="Content"/>; <c>null</c> when the source has no pages.</param>
/// <param name="Source">The original file to keep; <c>null</c> when the document was not added from a file.</param>
/// <param name="SourceAccess">Whether the file may be downloaded; <c>null</c> keeps the current choice (follow the tenant for a new document).</param>
public sealed record SaveRagDocumentCommand(
    string Title,
    string? Description,
    IReadOnlyList<string>? Tags,
    int Importance,
    string FileName,
    string ContentType,
    string Content,
    long? FileSizeBytes = null,
    long? LineCount = null,
    IReadOnlyList<Lari.AI.Core.Documents.Domain.SourceSpan>? PageSpans = null,
    RagSourceUpload? Source = null,
    RagSourceAccess? SourceAccess = null);
