using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>
/// Orchestrates an ephemeral, non-indexing preview of a document: parse,
/// chunk with the same options the save would use, and attach deterministic
/// metadata suggestions, without writing to the catalog, vector store,
/// keyword backend, or graph store.
/// </summary>
public interface IRagDocumentPreviewService
{
    /// <summary>Chunks the file and builds a preview that expires after the configured time.</summary>
    ValueTask<RagDocumentPreview> CreatePreviewAsync(
        string tenantId,
        Guid collectionId,
        string fileName,
        string contentType,
        long fileSizeBytes,
        Stream content,
        ChunkingOptions chunkingOptions,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the preview, or <c>null</c> when there is none for the tenant.</summary>
    ValueTask<RagDocumentPreview?> GetPreviewAsync(
        Guid previewId,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Generates an LLM description suggestion for an existing preview and
    /// attaches it to the cached suggestions. Throws
    /// <see cref="RagPreviewNotFoundException"/>, <see cref="RagPreviewExpiredException"/>,
    /// <see cref="LlmDescriptionUnavailableException"/>, or
    /// <see cref="LlmDescriptionInvalidException"/> — the LLM is never called
    /// as part of upload/preview creation, only from this explicit action.
    /// </summary>
    ValueTask<RagDescriptionSuggestionResult> GenerateDescriptionAsync(
        string tenantId,
        Guid previewId,
        int maxCharacters,
        string? language,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates and single-use-consumes a preview for the definitive save: the preview must belong to this tenant/collection, not
    /// have expired, and its fingerprint (file bytes + chunking config) must
    /// match exactly what was previewed — otherwise the save must never
    /// silently index different content/chunks than what the admin reviewed.
    /// On success, returns the extracted text to index with its page spans and the preview
    /// cannot be consumed again (whether this call succeeds or fails).
    /// Throws <see cref="RagPreviewNotFoundException"/>,
    /// <see cref="RagPreviewExpiredException"/>, or
    /// <see cref="RagPreviewMismatchException"/>.
    /// </summary>
    ValueTask<RagPreviewContent> ConsumePreviewAsync(
        string tenantId,
        Guid collectionId,
        Guid previewId,
        byte[] fileBytes,
        ChunkingOptions chunkingOptions,
        CancellationToken cancellationToken = default);
}

/// <summary>The content a consumed preview hands to the save: the extracted text and where each page lies in it.</summary>
/// <param name="Text">The full extracted text, not the truncated copy the preview response shows.</param>
/// <param name="PageSpans">Where each page lies in <paramref name="Text"/>; <c>null</c> when the source has no pages.</param>
public sealed record RagPreviewContent(
    string Text,
    IReadOnlyList<Lari.AI.Core.Documents.Domain.SourceSpan>? PageSpans = null);

/// <summary>
/// A cached preview plus the (server-only) extracted text it was built from,
/// the collection it was scoped to, and a fingerprint over the file bytes
/// and chunking configuration. Neither the extracted text, the
/// collection id redundancy, nor the fingerprint are part of the public
/// <see cref="RagDocumentPreview"/> contract returned to the browser.
/// </summary>
public sealed record RagDocumentPreviewCacheEntry(
    RagDocumentPreview Preview,
    string ExtractedText,
    Guid CollectionId,
    string Fingerprint,
    IReadOnlyList<Lari.AI.Core.Documents.Domain.SourceSpan>? PageSpans = null);

/// <summary>
/// Ephemeral storage for <see cref="RagDocumentPreviewCacheEntry"/>, keyed by
/// tenant and preview id. Does not enforce TTL itself — expiry is the
/// service's responsibility, since only it can distinguish "never existed"
/// (404) from "existed but expired" (409). The default implementation is
/// in-memory and single-instance only; a distributed deployment must supply
/// a shared implementation (e.g. Redis, key <c>rag-preview:{tenantId}:{previewId}</c>).
/// </summary>
public interface IRagDocumentPreviewCache
{
    /// <summary>Stores the entry.</summary>
    ValueTask SetAsync(
        RagDocumentPreviewCacheEntry entry,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the entry, or <c>null</c> when there is none.</summary>
    ValueTask<RagDocumentPreviewCacheEntry?> GetAsync(
        Guid previewId,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the entry.</summary>
    ValueTask RemoveAsync(
        Guid previewId,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically retrieves and removes the entry: under concurrent calls with the same id, at
    /// most one caller gets a non-null result.
    /// </summary>
    ValueTask<RagDocumentPreviewCacheEntry?> TakeAsync(
        Guid previewId,
        string tenantId,
        CancellationToken cancellationToken = default);
}
