namespace Lari.AI.Core.Retrieval.Domain;

/// <summary>
/// A document of a collection as stored in the catalog, with its ingestion state.
/// </summary>
/// <param name="Id">Document identifier.</param>
/// <param name="TenantId">Owning tenant.</param>
/// <param name="CollectionId">The collection the document belongs to.</param>
/// <param name="Title">Document title.</param>
/// <param name="Description">Description of the document.</param>
/// <param name="Tags">Free-form labels.</param>
/// <param name="Importance">Importance weight of the document used when ranking.</param>
/// <param name="FileName">Original file name.</param>
/// <param name="ContentType">Media type of the file.</param>
/// <param name="Content">The extracted text.</param>
/// <param name="Status">Ingestion status.</param>
/// <param name="ChunkIds">Identifiers of the chunks written to the stores.</param>
/// <param name="Error">Why ingestion failed; <c>null</c> when it did not.</param>
/// <param name="CreatedAt">When the document was created.</param>
/// <param name="UpdatedAt">When the document was last updated.</param>
public sealed record RagDocumentRecord(
    Guid Id,
    string TenantId,
    Guid CollectionId,
    string Title,
    string Description,
    IReadOnlyList<string> Tags,
    int Importance,
    string FileName,
    string ContentType,
    string Content,
    RagDocumentStatus Status,
    IReadOnlyList<string> ChunkIds,
    string? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>
    /// SHA-256 of the content (see <see cref="RagContentHash"/>), set when the document is added or its content is replaced. Null
    /// for rows stored before this member existed: a collection computes the hash from <see cref="Content"/> in that case.
    /// </summary>
    public string? ContentHash { get; init; }

    /// <summary>
    /// The user whose request last started the ingestion of this document (upload, import, content update or retry). The
    /// embedding and entity-extraction usage of every ingestion attempt, including a background recovery attempt that runs
    /// without a request, is attributed to this user in the usage analytics. Null for a document that a system process
    /// (a re-index) created and for rows stored before this member existed.
    /// </summary>
    public string? RequestedByUserId { get; init; }

    /// <summary>
    /// A non-fatal note on a <c>Ready</c> document, such as <c>graph_incomplete</c> (the vectors are searchable, but entity
    /// extraction failed or the graph write failed, so the graph is missing or partial). Null when there is none; a new
    /// ingestion attempt clears it.
    /// </summary>
    public string? Warning { get; init; }

    /// <summary>
    /// Set while a knowledge-graph rebuild of this <c>Ready</c> document runs (see <c>IRagManagementService.RebuildGraphAsync</c>): the
    /// time the rebuild's lease ends. A rebuild that crashed leaves a marker that simply expires, so it never blocks a new one for
    /// long. Null when no rebuild runs; independent of the ingestion claim, which only a <c>Processing</c> document holds.
    /// </summary>
    public DateTimeOffset? GraphRebuildUntil { get; init; }

    /// <summary>
    /// The kept original file; null for a document added as text, for one stored before files were kept and when the file
    /// could not be stored.
    /// </summary>
    public RagSourceFile? SourceFile { get; init; }

    /// <summary>Size of the original file in bytes; 0 when unknown.</summary>
    public long FileSizeBytes { get; init; }
    /// <summary>Number of lines of the original text; 0 when unknown.</summary>
    public long LineCount { get; init; }

    // Ingestion state (see IRagCatalogStore.TryClaimDocumentAsync). Every member is optional with a default, so rows
    // stored before these members existed keep deserializing.

    /// <summary>Identifier of the worker that holds the ingestion claim; null when nobody does.</summary>
    public string? ClaimedBy { get; init; }

    /// <summary>When the claim lease ends; a claim whose lease has ended can be taken by another worker.</summary>
    public DateTimeOffset? ClaimExpiresAt { get; init; }

    /// <summary>Number of ingestion attempts made so far.</summary>
    public int Attempt { get; init; }

    /// <summary>The document is not claimable before this time (retry back-off); null means immediately.</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>Chunks the current attempt will write (0 until chunking finished).</summary>
    public int ChunksTotal { get; init; }

    /// <summary>Chunks written so far by the current attempt.</summary>
    public int ChunksDone { get; init; }

    /// <summary>
    /// Chunking options the uploader chose. Null means the service default that
    /// <c>AddDocumentAsync</c> uses without options, so a retry re-runs the document with the same strategy.
    /// </summary>
    public ChunkingOptions? IndexingOptions { get; init; }

    /// <summary>
    /// Page spans over <see cref="Content"/> (see <see cref="Lari.AI.Core.Documents.Domain.DocumentContent.PageSpans"/>), kept
    /// so every ingestion attempt, including a recovery re-run, can record the page of each chunk. Null for a document
    /// without pages and for rows stored before this member existed.
    /// </summary>
    public IReadOnlyList<Lari.AI.Core.Documents.Domain.SourceSpan>? PageSpans { get; init; }

    /// <summary>
    /// While an update of an indexed document is being ingested: the version it replaces, whose chunks stay searchable. It comes back
    /// when the update fails, also after a restart. Null otherwise.
    /// </summary>
    public RagDocumentRecord? PreviousVersion { get; init; }

    /// <summary>
    /// The chunk ids an unfinished update is writing, recorded before they are written, so that the next attempt can remove them
    /// without touching the chunks of <see cref="PreviousVersion"/>. Null otherwise.
    /// </summary>
    public IReadOnlyList<string>? PendingChunkIds { get; init; }
}
