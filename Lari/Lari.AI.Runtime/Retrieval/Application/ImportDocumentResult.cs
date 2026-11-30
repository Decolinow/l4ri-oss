using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// Per-file outcome of a batch import. A failed file carries the reason in
/// <see cref="Error"/>; a succeeded file may carry a non-fatal
/// <see cref="Warning"/> (e.g. a chunking strategy fallback). With background ingestion
/// (<c>Rag:Ingestion:Background</c>) a succeeded file is only queued: <see cref="Status"/> is
/// <see cref="RagDocumentStatus.Processing"/> and <see cref="ChunkCount"/> is 0 until the worker has indexed it.
/// </summary>
public sealed record ImportDocumentResult(
    string FileName,
    bool Succeeded,
    Guid? DocumentId = null,
    int ChunkCount = 0,
    string? Warning = null,
    string? Error = null,
    RagDocumentStatus? Status = null,
    string? Code = null,
    Guid? ExistingDocumentId = null);
