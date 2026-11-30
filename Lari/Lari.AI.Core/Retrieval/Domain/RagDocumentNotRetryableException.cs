namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// Thrown by <c>IRagManagementService.RetryDocumentAsync</c> when the document is not <see cref="RagDocumentStatus.Failed"/>:
/// only a failed document can be retried. The administrator API answers it with 409.
/// </summary>
public sealed class RagDocumentNotRetryableException(Guid documentId, RagDocumentStatus status)
    : InvalidOperationException($"Document {documentId} is {status}; only a Failed document can be retried.")
{
    /// <summary>The document that cannot be retried.</summary>
    public Guid DocumentId { get; } = documentId;

    /// <summary>The status of the document that made the retry refuse.</summary>
    public RagDocumentStatus Status { get; } = status;
}
