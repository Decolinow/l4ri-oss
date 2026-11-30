namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Thrown when a document is added to (or its content changed in) a collection that already holds another document with the
/// same content (<see cref="RagContentHash"/>). <c>IRagManagementService.AddDocumentAsync</c> and <c>UpdateDocumentAsync</c>
/// throw it, and a durable catalog throws it when its unique index on <c>(collectionId, contentHash)</c> rejects a write that
/// raced with another one. The administrator API answers it with 409 and the code <see cref="Code"/>.
/// </summary>
public sealed class RagDuplicateDocumentException(
    Guid collectionId,
    string contentHash,
    Guid existingDocumentId,
    string existingTitle,
    RagDocumentStatus existingStatus)
    : InvalidOperationException(BuildMessage(existingDocumentId, existingTitle, existingStatus))
{
    /// <summary>Stable error code of the API answer.</summary>
    public const string Code = "rag_document_duplicate";

    /// <summary>The collection that already holds the content.</summary>
    public Guid CollectionId { get; } = collectionId;

    /// <summary>The content hash that matched.</summary>
    public string ContentHash { get; } = contentHash;

    /// <summary>The document that already holds the content.</summary>
    public Guid ExistingDocumentId { get; } = existingDocumentId;

    /// <summary>Title of that document.</summary>
    public string ExistingTitle { get; } = existingTitle;

    /// <summary>Status of that document.</summary>
    public RagDocumentStatus ExistingStatus { get; } = existingStatus;

    private static string BuildMessage(Guid id, string title, RagDocumentStatus status)
        => status == RagDocumentStatus.Deleting
            ? $"The collection holds a document with the same content that is being deleted: '{title}' ({id}). Try again when the delete has finished."
            : $"The collection already holds a document with the same content: '{title}' ({id}).";
}
