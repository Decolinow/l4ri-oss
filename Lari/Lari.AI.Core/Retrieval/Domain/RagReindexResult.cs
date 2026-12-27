namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>The outcome of re-indexing a collection from the documents stored in the catalog.</summary>
/// <param name="CollectionId">The collection that was re-indexed.</param>
/// <param name="DocumentsChecked">Ready documents of the collection that were considered.</param>
/// <param name="Requeued">Documents put back into <see cref="RagDocumentStatus.Processing"/> and indexed again from their stored content.</param>
/// <param name="Ready">Requeued documents that are <see cref="RagDocumentStatus.Ready"/> again once the call returns.</param>
/// <param name="Failed">Requeued documents that ended <see cref="RagDocumentStatus.Failed"/>; the others are waiting for a retry of the recovery worker.</param>
public sealed record RagReindexResult(
    Guid CollectionId,
    int DocumentsChecked,
    int Requeued,
    int Ready,
    IReadOnlyList<Guid> Failed);
