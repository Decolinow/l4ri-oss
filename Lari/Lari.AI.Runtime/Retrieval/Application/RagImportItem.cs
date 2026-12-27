namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// A single file to import into a RAG collection. <see cref="Content"/> is the
/// already-extracted text of the file when <see cref="ContentAlreadyExtracted"/>
/// is true (binary parsing happens upstream). The false default preserves the
/// legacy service contract for callers that provide parser input as text.
/// <see cref="ContentSize"/> carries the original uploaded byte length so
/// <see cref="Lari.AI.Core.Retrieval.Domain.RagImportSettings.MaxFileSizeMb"/> can be enforced per file;
/// when omitted the size limit is not enforced for that file.
/// <see cref="Source"/> is the original file to keep, and <see cref="SourceAccess"/> says whether it may be downloaded.
/// </summary>
public sealed record RagImportItem(
    string FileName,
    string ContentType,
    string Content,
    long? ContentSize = null,
    bool ContentAlreadyExtracted = false,
    IReadOnlyList<Lari.AI.Core.Documents.Domain.SourceSpan>? PageSpans = null,
    Lari.AI.Core.Retrieval.Domain.RagSourceUpload? Source = null,
    Lari.AI.Core.Retrieval.Domain.RagSourceAccess? SourceAccess = null);
