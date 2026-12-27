using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>Stores the collections and documents of the knowledge base.</summary>
public interface IRagCatalogStore
{
    /// <summary>Returns the collection, or <c>null</c> when the tenant has none with that id.</summary>
    ValueTask<RagCollectionRecord?> GetCollectionAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the collections of the tenant.</summary>
    ValueTask<IReadOnlyList<RagCollectionRecord>> ListCollectionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a collection.</summary>
    ValueTask UpsertCollectionAsync(
        RagCollectionRecord collection,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the collection; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteCollectionAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the document, or <c>null</c> when the tenant has none with that id.</summary>
    ValueTask<RagDocumentRecord?> GetDocumentAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the documents of a collection.</summary>
    ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsAsync(
        Guid collectionId,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The documents of a collection as <see cref="ListDocumentsAsync"/> returns them, but with an empty
    /// <see cref="RagDocumentRecord.Content"/>, for callers that only read the other fields. Never write such a record back.
    /// A store overrides this to leave the text in the database; the default reads it and drops it.
    /// </summary>
    async ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentSummariesAsync(
        Guid collectionId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => (await ListDocumentsAsync(collectionId, tenantId, cancellationToken))
            .Select(document => document with
            {
                Content = string.Empty,
                PreviousVersion = document.PreviousVersion is { } previous ? previous with { Content = string.Empty } : null
            })
            .ToArray();

    /// <summary>Creates or replaces a document.</summary>
    ValueTask UpsertDocumentAsync(
        RagDocumentRecord document,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the document; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteDocumentAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically claims a document for ingestion. Succeeds only when the document is
    /// <see cref="RagDocumentStatus.Processing"/>, its <see cref="RagDocumentRecord.NextAttemptAt"/> is null or not after
    /// <paramref name="now"/>, and the previous claim is empty or expired
    /// (<see cref="RagDocumentRecord.ClaimExpiresAt"/> not after <paramref name="now"/>); it then sets
    /// <see cref="RagDocumentRecord.ClaimedBy"/> and <see cref="RagDocumentRecord.ClaimExpiresAt"/>
    /// (<c>now + lease</c>) in one atomic operation and returns the updated record. Returns null when the document
    /// cannot be claimed (unknown, another tenant, not Processing, backed off or claimed). Implementers that do not
    /// support it inherit a default that throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<RagDocumentRecord?> TryClaimDocumentAsync(
        Guid id,
        string tenantId,
        string claimedBy,
        DateTimeOffset now,
        TimeSpan lease,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support claiming documents for ingestion.");

    /// <summary>
    /// Lists the tenant's documents in the given status across all collections, oldest
    /// <see cref="RagDocumentRecord.UpdatedAt"/> first, at most <paramref name="limit"/>. The default throws
    /// <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsByStatusAsync(
        string tenantId,
        RagDocumentStatus status,
        int limit,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support listing documents by status.");

    /// <summary>
    /// Counts the documents of every tenant by status and by the <c>graph_incomplete</c> warning, for the <c>rag.documents</c> gauge.
    /// The default returns nothing, so a store that does not implement it leaves the gauge empty.
    /// </summary>
    ValueTask<IReadOnlyList<RagDocumentCount>> CountDocumentsAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<RagDocumentCount>>([]);

    /// <summary>
    /// Compare-and-set renewal of an ingestion claim: only when the document is still
    /// <see cref="RagDocumentStatus.Processing"/> and <see cref="RagDocumentRecord.ClaimedBy"/> equals
    /// <paramref name="claimedBy"/> it sets <see cref="RagDocumentRecord.ClaimExpiresAt"/> to
    /// <paramref name="expiresAt"/> and <see cref="RagDocumentRecord.ChunksDone"/> to <paramref name="chunksDone"/>.
    /// Returns false when the document is no longer Processing or the claim moved: the worker's signal to stop.
    /// The default throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<bool> RenewClaimAsync(
        Guid id,
        string tenantId,
        string claimedBy,
        DateTimeOffset expiresAt,
        int chunksDone,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support renewing ingestion claims.");
}
