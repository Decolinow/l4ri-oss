namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// What a check of the vector store found for the documents of one collection: a <see cref="RagDocumentStatus.Ready"/> document whose
/// catalog row lists chunks that the vector store no longer holds (a store that restarted without persistence, or a lost collection)
/// is searchable in the catalog but returns nothing.
/// </summary>
/// <param name="CollectionId">The collection that was checked.</param>
/// <param name="DocumentsChecked">Ready documents whose chunks were read back from the vector store.</param>
/// <param name="DocumentsMissingVectors">Ids of the checked documents with at least one chunk absent from the vector store.</param>
public sealed record RagVectorCheck(
    Guid CollectionId,
    int DocumentsChecked,
    IReadOnlyList<Guid> DocumentsMissingVectors)
{
    /// <summary>True when every checked document has all its chunks in the vector store.</summary>
    public bool IsComplete => DocumentsMissingVectors.Count == 0;
}
