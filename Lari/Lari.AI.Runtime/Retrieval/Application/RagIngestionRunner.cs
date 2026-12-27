using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Lari.AI.Runtime.Billing.Application;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Shared.Errors;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>Progress of one ingestion attempt: chunks written to the vector store so far.</summary>
internal readonly record struct IngestionProgress(int ChunksTotal, int ChunksDone);

/// <summary>The ingestion claim moved or the document left <see cref="RagDocumentStatus.Processing"/> while a worker ran it.</summary>
internal sealed class IngestionClaimLostException(Guid documentId)
    : InvalidOperationException($"The ingestion claim of document {documentId} was lost.");

/// <summary>
/// Retry behavior of a worker attempt: a retryable failure below <see cref="MaxAttempts"/> keeps the document
/// <see cref="RagDocumentStatus.Processing"/> with a back-off; anything else ends <see cref="RagDocumentStatus.Failed"/>.
/// The synchronous add and update pass no policy, so they fail at once as before.
/// </summary>
internal sealed record IngestionRetryPolicy(int MaxAttempts, Func<int, TimeSpan> Backoff);

/// <summary>The result of <see cref="RagIngestionRunner.RebuildGraphAsync"/>.</summary>
internal enum GraphRebuildStatus
{
    /// <summary>The graph of the document was replaced by a fresh extraction.</summary>
    Rebuilt,

    /// <summary>The rebuild did not complete; the previous graph is kept unless the failure came after its removal. The cause is logged.</summary>
    Failed,

    /// <summary>The tenant has no graph store or no entity extractor: nothing was read or paid for.</summary>
    NoGraphStore
}

internal readonly record struct GraphRebuildOutcome(GraphRebuildStatus Status, string? Reason = null);

/// <summary>
/// The ingestion pipeline of one document: chunk, embed and write in batches of 64, keyword and graph indexing,
/// compensation of what a failed attempt wrote, and the final <see cref="RagDocumentStatus.Ready"/> or
/// <see cref="RagDocumentStatus.Failed"/> catalog write. <see cref="DefaultRagManagementService"/> calls it for the
/// synchronous add and update and for the recovery worker; a worker can run it on a persisted record because the chunking
/// options live on the record (<see cref="RagDocumentRecord.IndexingOptions"/>).
/// </summary>
internal sealed class RagIngestionRunner
{
    /// <summary>Chunks embedded and written per batch; also the granularity of progress.</summary>
    internal const int EmbeddingBatchSize = 64;

    /// <summary>The error of a document whose content produces no chunk; not worth retrying.</summary>
    /// <summary>The <see cref="RagDocumentRecord.Warning"/> of a document that is searchable but whose entity graph is missing or partial.</summary>
    internal const string GraphIncompleteWarning = "graph_incomplete";

    /// <summary>
    /// The <see cref="RagDocumentRecord.Warning"/> of a document whose replacement failed: it is <c>Ready</c> again with the
    /// previous content and chunks, and <see cref="RagDocumentRecord.Error"/> says why the new content was not indexed.
    /// </summary>
    internal const string UpdateFailedWarning = "update_failed";

    /// <summary>
    /// The <see cref="RagDocumentRecord.Warning"/> of a document that is searchable by vector but whose keyword index write failed: the
    /// keyword backend is best effort, so its failure does not fail the ingestion. When the entity graph is incomplete as well, the graph
    /// warning is the one kept.
    /// </summary>
    internal const string KeywordIncompleteWarning = "keyword_incomplete";

    /// <summary>
    /// The <see cref="RagDocumentRecord.Warning"/> of a document that is searchable but whose file yielded very little text for its
    /// size, such as a scanned PDF read without OCR.
    /// </summary>
    internal const string LowTextWarning = "low_text";

    private const long LowTextFileBytes = 50_000;
    private const int LowTextCharactersPerPage = 100;

    // Only PDFs: a small amount of text in a large file is normal for office formats that carry pictures.
    internal static string? LowTextWarningFor(RagDocumentRecord document)
        => document.FileSizeBytes >= LowTextFileBytes
            && document.ContentType.Contains("pdf", StringComparison.OrdinalIgnoreCase)
            && document.Content.Count(character => !char.IsWhiteSpace(character))
                < LowTextCharactersPerPage * Math.Max(1, document.PageSpans?.Count ?? 1)
            ? LowTextWarning
            : null;

    internal const string NoIndexableContentMessage = "The document has no indexable content.";

    /// <summary>Concurrent model calls (entity extraction) or index writes (keyword) while one document is ingested.</summary>
    private const int IngestionParallelism = 4;
    private const int KeywordBatchSize = 64;

    private readonly IRagCatalogStore _catalog;
    private readonly ITextChunker _defaultChunker;
    private readonly int _defaultMaxTokensPerChunk;
    private readonly IChunkerFactory? _chunkerFactory;
    private readonly IKeywordRetrievalBackend? _keywordBackend;
    private readonly IEntityExtractor? _entityExtractor;
    private readonly Func<string, string?, RagCollectionRecord?, CancellationToken, ValueTask<(IVectorStore VectorStore, IRagService Rag)>> _resolveStore;
    private readonly Func<string, CancellationToken, ValueTask<IVectorStore>> _resolveVectorStore;
    private readonly Func<string, CancellationToken, ValueTask<(IGraphDocumentStore DocumentStore, IGraphRetrievalBackend? RetrievalBackend)>> _resolveGraphStores;
    private readonly Func<RagCollectionRecord, RagDocumentRecord, CancellationToken, Task<bool>> _deleteChunks;
    private readonly ILogger _logger;
    private readonly TimeSpan _claimLease;
    private readonly TimeProvider _time;
    private readonly bool _failDocumentOnExtractionError;
    private readonly IModelCallUsageRecorder? _usageRecorder;
    private readonly int _maxChunksPerDocument;

    public RagIngestionRunner(
        IRagCatalogStore catalog,
        ITextChunker defaultChunker,
        int defaultMaxTokensPerChunk,
        IChunkerFactory? chunkerFactory,
        IKeywordRetrievalBackend? keywordBackend,
        IEntityExtractor? entityExtractor,
        Func<string, string?, RagCollectionRecord?, CancellationToken, ValueTask<(IVectorStore VectorStore, IRagService Rag)>> resolveStore,
        Func<string, CancellationToken, ValueTask<IVectorStore>> resolveVectorStore,
        Func<string, CancellationToken, ValueTask<(IGraphDocumentStore DocumentStore, IGraphRetrievalBackend? RetrievalBackend)>> resolveGraphStores,
        Func<RagCollectionRecord, RagDocumentRecord, CancellationToken, Task<bool>> deleteChunks,
        ILogger logger,
        TimeSpan? claimLease = null,
        TimeProvider? timeProvider = null,
        bool failDocumentOnEntityExtractionError = false,
        IModelCallUsageRecorder? usageRecorder = null,
        int maxChunksPerDocument = RagIngestionOptions.DefaultMaxChunksPerDocument)
    {
        _maxChunksPerDocument = maxChunksPerDocument;
        _usageRecorder = usageRecorder;
        _failDocumentOnExtractionError = failDocumentOnEntityExtractionError;
        _catalog = catalog;
        _defaultChunker = defaultChunker;
        _defaultMaxTokensPerChunk = defaultMaxTokensPerChunk;
        _chunkerFactory = chunkerFactory;
        _keywordBackend = keywordBackend;
        _entityExtractor = entityExtractor;
        _resolveStore = resolveStore;
        _resolveVectorStore = resolveVectorStore;
        _resolveGraphStores = resolveGraphStores;
        _deleteChunks = deleteChunks;
        _logger = logger;
        _claimLease = claimLease ?? RagIngestionOptions.DefaultLease;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Runs one ingestion attempt and writes <see cref="RagDocumentStatus.Ready"/>. On failure the chunks the attempt
    /// wrote are removed and the outcome is recorded: <see cref="RagDocumentStatus.Failed"/>, or, with a
    /// <paramref name="retry"/> policy and a retryable error below its limit, <see cref="RagDocumentStatus.Processing"/>
    /// with <see cref="RagDocumentRecord.Attempt"/> incremented and a <see cref="RagDocumentRecord.NextAttemptAt"/> (a failed
    /// write of that state is logged and leaves the document <see cref="RagDocumentStatus.Processing"/> for a worker to
    /// retry); the original exception is rethrown. When the record carries a claim (<see cref="RagDocumentRecord.ClaimedBy"/>)
    /// the runner keeps the lease alive (a timer at a third of the lease, plus after every batch), guards every write with
    /// a compare-and-set renewal, and stops with <see cref="IngestionClaimLostException"/> when the claim moved or the
    /// document left <c>Processing</c> (deleted, updated): nothing is written then, and only the chunks this attempt wrote
    /// are removed by id so that the new owner's chunks stay. A cancellation (host shutdown, aborted request) of a claimed
    /// document releases the claim and leaves it <c>Processing</c> for the worker.
    /// </summary>
    /// <param name="cleanBeforeAttempt">
    /// Remove whatever a previous attempt left (vector chunks by document id, keyword entries of the recorded chunk ids,
    /// graph document) before chunking, so a retry never leaves two sets of chunks. A brand-new document has nothing to
    /// remove and passes false.
    /// </param>
    /// <param name="retry">Retry behavior of a recovery worker attempt; null for the synchronous add and update.</param>
    /// <param name="replaces">
    /// The <c>Ready</c> record that <paramref name="document"/> replaces in an update. Its chunks stay searchable while the new ones
    /// are written (the caller does not delete them first): on success they are removed by id, and on failure only the new chunks are
    /// removed and this record is written back with <see cref="UpdateFailedWarning"/>, so a failed replacement loses nothing.
    /// </param>
    public async ValueTask<RagDocumentRecord> RunAsync(
        RagCollectionRecord collection,
        RagDocumentRecord document,
        IProgress<IngestionProgress>? progress,
        CancellationToken cancellationToken,
        bool cleanBeforeAttempt = true,
        IngestionRetryPolicy? retry = null,
        RagDocumentRecord? replaces = null)
    {
        var tenantId = document.TenantId;
        // A recovery worker has only the record: the version an unfinished update replaces is on it.
        replaces ??= document.PreviousVersion;
        var ingestStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        // Chunking, embedding and graph extraction below are billed to the user whose request started this ingestion, also
        // when a background worker runs it long after that request ended (the record keeps the user).
        using var usageScope = ModelCallUsageScope.Begin(new ModelCallAttribution(
            tenantId, document.RequestedByUserId, ModuleName: "rag", Collection: collection.Name));
        await using var keepAlive = document.ClaimedBy is null
            ? null
            : new ClaimKeepAlive(this, document, cancellationToken);
        var token = keepAlive?.Token ?? cancellationToken;
        string[]? chunkIds = null;
        try
        {
            // An attempt that recorded the ids it was about to write is resumed: what it wrote and is still planned is kept.
            var resume = replaces is null && cleanBeforeAttempt && document.PendingChunkIds is { Count: > 0 };
            if (replaces is null && cleanBeforeAttempt && !resume)
            {
                await _deleteChunks(collection, document, token);
            }

            // Resolved before chunking: the semantic chunker embeds with the model that will embed its chunks.
            var (store, rag) = await _resolveStore(tenantId, collection.EmbeddingModuleName, collection, token);
            var (chunker, maxTokensPerChunk, overlapTokens) =
                ResolveChunking(document.IndexingOptions, tenantId, rag as DefaultRagService);

            TextChunk[] chunks;
            try
            {
                chunks = (await chunker.ChunkAsync(
                        document.Content,
                        maxTokensPerChunk,
                        overlapTokens: overlapTokens,
                        token))
                    .Where(chunk => !string.IsNullOrWhiteSpace(chunk.Content))
                    .ToArray();
            }
            catch (SupportingCallBlockedException blocked)
            {
                // The semantic chunker embeds sentences and is held against the budgets like the chunk embedding below.
                throw new LariException(LariErrorCategory.BudgetExceeded, blocked.Reason);
            }

            if (chunks.Length == 0)
            {
                throw new InvalidOperationException(NoIndexableContentMessage);
            }

            if (chunks.Length > _maxChunksPerDocument)
            {
                throw new RagDocumentTooLargeException("chunks", chunks.Length, _maxChunksPerDocument);
            }

            // The model that embeds the chunks is stored with each of them, so a mixed collection can be told apart afterwards.
            var embedder = rag as DefaultRagService;
            var embeddingModel = embedder?.EmbedderModel;
            var ragDocuments = chunks.Select((chunk, index) =>
            {
                var metadata = WithEmbeddingModel(CreateMetadata(document, chunk, index), embeddingModel);
                return new RagDocument(
                    ChunkId(document.Id, index, embedder?.EmbedderModule, chunk.Content, metadata),
                    chunk.Content,
                    metadata);
            }).ToArray();
            chunkIds = ragDocuments.Select(item => item.Id).ToArray();

            // Ids an earlier attempt recorded and this one does not plan: other text, settings or embedding model.
            if (document.PendingChunkIds is { Count: > 0 } abandoned)
            {
                var stale = abandoned.Except(chunkIds).Except(replaces?.ChunkIds ?? []).ToArray();
                if (stale.Length > 0)
                {
                    await CompensateWrittenChunksAsync(collection, document, stale);
                }
            }

            // With a claim the total is persisted once, so that a status poll can show done / total. An update that keeps the previous
            // version also records the ids it is about to write, before any of them reaches a store.
            document = document with
            {
                PendingChunkIds = document.PreviousVersion is null && document.ClaimedBy is null ? null : chunkIds
            };
            document = await RecordChunksTotalAsync(document, chunks.Length, token);

            // The service embeds and upserts in batches of 64 itself; slicing here keeps the same batching and lets the
            // attempt report progress and renew its claim after every batch.
            // A chunk id is made of everything its stored point is made of, so a point that exists needs no second write.
            var stored = await ReadStoredIdsAsync(store, collection, document, chunkIds, token);
            var missing = ragDocuments.Where(item => !stored.Contains(item.Id)).ToArray();
            if (replaces is not null && embedder is not null)
            {
                var copied = await CopyUnchangedVectorsAsync(store, collection, replaces, embeddingModel, missing, token);
                missing = missing.Where(item => !copied.Contains(item.Id)).ToArray();
            }

            var written = chunks.Length - missing.Length;
            if (written > 0)
            {
                keepAlive?.Report(written);
                await RenewClaimAsync(document, written, token);
            }

            progress?.Report(new IngestionProgress(chunks.Length, written));
            foreach (var batch in missing.Chunk(EmbeddingBatchSize))
            {
                token.ThrowIfCancellationRequested();
                // The embedding call passes the budget check before it is made. A used-up budget is the user-visible stop
                // of the ingestion: it ends the document as a budget failure, which is not retried because the budget does not change by waiting.
                IAsyncDisposable hold;
                try
                {
                    hold = await SupportingModelCalls.BeginAsync(
                        _usageRecorder, EmbeddingUsagePurpose.RagIngest, batch.Sum(item => (long)item.Content.Length) / 4, token);
                }
                catch (SupportingCallBlockedException blocked)
                {
                    throw new LariException(LariErrorCategory.BudgetExceeded, blocked.Reason);
                }

                await using (hold)
                {
                    await rag.IngestAsync(
                        collection.VectorStoreName,
                        batch,
                        token);
                }

                written += batch.Length;
                keepAlive?.Report(written);
                progress?.Report(new IngestionProgress(chunks.Length, written));
                await RenewClaimAsync(document, written, token);
            }

            // A store that accepted the writes but does not hold them (in-memory data lost, a collection recreated) would leave a
            // Ready document that never answers: read a sample back before the catalog says Ready.
            await VerifyChunksPersistedAsync(collection, document, chunkIds, token);

            // Index into keyword backend for hybrid search. The vectors are written and usable: a keyword backend that fails
            // keeps the document Ready with a warning instead of failing it (budget and cancellation still stop the ingestion).
            var keywordWarning = await IndexKeywordEntriesAsync(collection, document, chunks, chunkIds, token);

            var graphWarning = await IndexGraphDocumentAsync(document, chunks, token, replacing: replaces is not null || resume);

            // The renewal is a compare-and-set on "still Processing and still my claim": a document that was deleted or
            // updated while the attempt ran is never moved back to Ready. The catalog has no conditional upsert, so a
            // change landing between this check and the write below still wins the race; the window is that narrow.
            await RenewClaimAsync(document, chunks.Length, token);
            var ready = document with
            {
                Status = RagDocumentStatus.Ready,
                ChunkIds = chunkIds,
                Error = null,
                Warning = graphWarning ?? keywordWarning ?? LowTextWarningFor(document),
                GraphRebuildUntil = null,
                PreviousVersion = null,
                PendingChunkIds = null,
                ClaimedBy = null,
                ClaimExpiresAt = null,
                ChunksTotal = document.ClaimedBy is null ? document.ChunksTotal : chunks.Length,
                ChunksDone = document.ClaimedBy is null ? document.ChunksDone : chunks.Length,
                NextAttemptAt = null,
                UpdatedAt = _time.GetUtcNow()
            };
            await _catalog.UpsertDocumentAsync(ready, token);
            if (replaces is not null)
            {
                await RemoveReplacedChunksAsync(collection, replaces, chunkIds);
            }

            LariDiagnostics.RagIngestDocumentsCounter.Add(
                1,
                new KeyValuePair<string, object?>(
                    "outcome",
                    graphWarning is null ? LariDiagnostics.RagOutcomeReady : LariDiagnostics.RagOutcomeReadyGraphIncomplete));
            LariDiagnostics.RagIngestChunksCounter.Add(chunks.Length);
            LariDiagnostics.RagIngestDurationHistogram.Record(System.Diagnostics.Stopwatch.GetElapsedTime(ingestStarted).TotalSeconds);
            return ready;
        }
        catch (Exception exception)
        {
            var claimLost = exception is IngestionClaimLostException
                || (keepAlive?.ClaimLost == true && exception is OperationCanceledException && !cancellationToken.IsCancellationRequested);

            var shutdown = document.ClaimedBy is not null
                && exception is OperationCanceledException
                && cancellationToken.IsCancellationRequested;
            var triesLeft = retry is not null && document.Attempt + 1 < retry.MaxAttempts && IsRetryable(exception);
            // A first indexing that will run again keeps what it wrote, so that the next attempt does not pay for it twice. An
            // update does not: its new chunks would answer next to the previous version until the retry.
            var resumable = !claimLost && replaces is null && document.PendingChunkIds is not null && (shutdown || triesLeft);

            // if ingestion fails partway (e.g. the
            // keyword backend or graph indexing throws after the vector store
            // already has the chunks), the vector-store chunks are now orphaned
            // — present in the vector store but the catalog document is marked
            // Failed, with no ChunkIds recorded to ever clean them up later.
            // Compensate best-effort before recording the failure.
            if (claimLost)
            {
                if (chunkIds is { Length: > 0 })
                {
                    await CompensateAfterLostClaimAsync(collection, document, chunkIds);
                }
            }
            else if (!resumable)
            {
                // Also what an earlier attempt recorded, when this one stopped before it planned its own chunks.
                string[] written = [.. (chunkIds ?? []).Union(document.PendingChunkIds ?? [])];
                if (written.Length > 0)
                {
                    if (replaces is not null)
                    {
                        // The previous version is still being served: its chunks, some of which the new plan may share, stay.
                        await CompensateWrittenChunksAsync(collection, document, [.. written.Except(replaces.ChunkIds)]);
                    }
                    else
                    {
                        await CompensateAsync(collection, document, tenantId, written);
                    }
                }
            }

            if (claimLost)
            {
                // The record belongs to someone else now (deleted, updated or claimed by another worker): never overwrite it.
                if (exception is IngestionClaimLostException)
                {
                    throw;
                }

                throw new IngestionClaimLostException(document.Id);
            }

            if (shutdown)
            {
                // Shutdown or an aborted request, not a failure: release the claim so that the worker can run the
                // document right away on the next pass. The attempt is not counted.
                await RecordOutcomeAsync(
                    document,
                    document with
                    {
                        Status = RagDocumentStatus.Processing,
                        PendingChunkIds = resumable ? document.PendingChunkIds : null,
                        ClaimedBy = null,
                        ClaimExpiresAt = null,
                        ChunksDone = 0,
                        UpdatedAt = _time.GetUtcNow()
                    });
                throw;
            }

            // A recovery attempt with tries left keeps the update pending; the previous version answers meanwhile.
            if (replaces is not null && !triesLeft)
            {
                await RestorePreviousAsync(document, replaces, exception);
                throw;
            }

            await RecordFailureAsync(document, exception, retry);
            throw;
        }
    }

    /// <summary>
    /// A replacement that failed leaves the previous version in place: its record goes back as <c>Ready</c>, with the reason in
    /// <see cref="RagDocumentRecord.Error"/> and the <see cref="UpdateFailedWarning"/> warning, and its chunks were never touched.
    /// </summary>
    private async Task RestorePreviousAsync(RagDocumentRecord attempt, RagDocumentRecord previous, Exception exception)
    {
        var restored = previous with
        {
            Status = RagDocumentStatus.Ready,
            Error = exception.Message,
            Warning = UpdateFailedWarning,
            ClaimedBy = null,
            ClaimExpiresAt = null,
            Attempt = 0,
            NextAttemptAt = null,
            UpdatedAt = _time.GetUtcNow()
        };
        if (await RecordOutcomeAsync(attempt, restored))
        {
            LariDiagnostics.RagIngestDocumentsCounter.Add(1, new KeyValuePair<string, object?>("outcome", LariDiagnostics.RagOutcomeFailed));
            _logger.LogWarning(
                exception,
                "Replacing document {DocumentId} in tenant {TenantId} failed; the previous version stays indexed.",
                previous.Id,
                previous.TenantId);
        }
    }

    /// <summary>Removes the chunks of the version that a successful replacement made obsolete, by id (the new chunks share the document id).</summary>
    private async Task RemoveReplacedChunksAsync(RagCollectionRecord collection, RagDocumentRecord previous, string[] kept)
    {
        // A chunk that did not change at all has the same id in both versions.
        string[] replaced = [.. previous.ChunkIds.Except(kept)];
        if (replaced.Length == 0)
        {
            return;
        }

        try
        {
            var vectorStore = await _resolveVectorStore(previous.TenantId, CancellationToken.None);
            foreach (var chunkId in replaced)
            {
                await vectorStore.DeleteAsync(collection.VectorStoreName, chunkId, CancellationToken.None);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Failed to remove the previous chunks of document {DocumentId} after it was replaced; the old and the new text are both searchable until they are removed.",
                previous.Id);
        }

        await DeleteKeywordEntriesAsync(collection, previous, replaced);
    }

    /// <summary>Whether another attempt can succeed: false for errors that repeat deterministically.</summary>
    internal static bool IsRetryable(Exception exception)
        => exception switch
        {
            ModuleNotEnabledException => false,
            ModuleNotConfiguredException => false,
            ArgumentException => false,
            InvalidOperationException { Message: NoIndexableContentMessage } => false,
            IngestionClaimLostException => false,
            SupportingCallBlockedException => false,
            // A spent budget repeats until the budget changes, and every attempt would spend provider tokens again.
            LariException { Category: LariErrorCategory.BudgetExceeded } => false,
            // The same input meets the same wall again: a vector of another length than the collection, an operation the
            // provider does not offer, and a request the provider refused as malformed or not allowed. Each attempt would
            // pay for the first batches and then wait before failing the same way.
            EmbeddingDimensionMismatchException => false,
            NotSupportedException => false,
            RagEmbeddingChangeRefusedException => false,
            LariException
            {
                Category: LariErrorCategory.InvalidRequest or LariErrorCategory.Unauthorized or LariErrorCategory.PolicyDenied
                    or LariErrorCategory.ContentFiltered or LariErrorCategory.ProviderQuotaExceeded
            } => false,
            HttpRequestException { StatusCode: System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized
                or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound
                or System.Net.HttpStatusCode.UnprocessableEntity } => false,
            EntityExtractionFailedException { InnerException: { } inner } => IsRetryable(inner),
            _ => true
        };

    private async Task RecordFailureAsync(RagDocumentRecord document, Exception exception, IngestionRetryPolicy? retry)
    {
        var now = _time.GetUtcNow();
        var attempt = retry is null ? document.Attempt : document.Attempt + 1;
        var retryable = retry is not null && attempt < retry.MaxAttempts && IsRetryable(exception);
        var next = retryable
            ? document with
            {
                Status = RagDocumentStatus.Processing,
                Error = exception.Message,
                Attempt = attempt,
                NextAttemptAt = now + retry!.Backoff(attempt),
                ClaimedBy = null,
                ClaimExpiresAt = null,
                ChunkIds = [],
                ChunksTotal = 0,
                ChunksDone = 0,
                UpdatedAt = now
            }
            : document with
            {
                Status = RagDocumentStatus.Failed,
                Error = exception.Message,
                Attempt = attempt,
                NextAttemptAt = null,
                PendingChunkIds = null,
                ClaimedBy = null,
                ClaimExpiresAt = null,
                UpdatedAt = now
            };
        if (!await RecordOutcomeAsync(document, next))
        {
            return;
        }

        if (!retryable)
        {
            // A scheduled retry is not an outcome yet; the document that ends Failed is.
            LariDiagnostics.RagIngestDocumentsCounter.Add(1, new KeyValuePair<string, object?>("outcome", LariDiagnostics.RagOutcomeFailed));
        }

        if (retry is null)
        {
            return;
        }

        if (retryable)
        {
            LariDiagnostics.RagIngestRetriedCounter.Add(1);
            _logger.LogWarning(
                exception,
                "Ingestion attempt {Attempt} of document {DocumentId} in tenant {TenantId} failed; retrying after {Backoff}.",
                attempt,
                document.Id,
                document.TenantId,
                retry.Backoff(attempt));
        }
        else
        {
            LariDiagnostics.RagIngestFailedPermanentCounter.Add(1);
            if (exception is ModuleNotConfiguredException notConfigured)
            {
                // A configuration gap an operator fixes in Admin > Modules, not a defect: one Warning, no stack trace. The document's
                // Error already holds the same user-facing message.
                _logger.LogWarning(
                    "Ingestion of document {DocumentId} failed: provider not configured. TenantHash={TenantHash} Provider={Provider} ErrorCode={ErrorCode} MissingParameters={MissingParameters}",
                    document.Id,
                    Lari.AI.Core.Observability.Domain.TenantHash.Compute(document.TenantId),
                    notConfigured.ModuleName,
                    ModuleNotConfiguredException.ErrorCode,
                    string.Join(",", notConfigured.MissingParameters));
                return;
            }

            _logger.LogError(
                exception,
                "Ingestion of document {DocumentId} in tenant {TenantId} failed permanently after {Attempt} attempt(s).",
                document.Id,
                document.TenantId,
                attempt);
        }
    }

    /// <summary>
    /// Writes a non-Ready outcome. With a claim the write is preceded by the compare-and-set renewal, so a record that was
    /// deleted or updated meanwhile is left alone. A failed write is logged: the document stays <c>Processing</c> and a
    /// worker retries it once the claim has expired. Returns whether the outcome was written.
    /// </summary>
    private async Task<bool> RecordOutcomeAsync(RagDocumentRecord document, RagDocumentRecord outcome)
    {
        try
        {
            if (document.ClaimedBy is not null
                && !await _catalog.RenewClaimAsync(
                    document.Id,
                    document.TenantId,
                    document.ClaimedBy,
                    _time.GetUtcNow() + _claimLease,
                    outcome.ChunksDone,
                    CancellationToken.None))
            {
                _logger.LogInformation(
                    "Document {DocumentId} changed while its ingestion ran; the outcome {Status} is not recorded.",
                    document.Id,
                    outcome.Status);
                return false;
            }

            await _catalog.UpsertDocumentAsync(outcome, CancellationToken.None);
            return true;
        }
        catch (Exception writeException)
        {
            // The document stays Processing; a recovery worker retries it once its claim has expired.
            _logger.LogError(
                writeException,
                "Failed to record the {Status} state of document {DocumentId} after an ingestion failure; " +
                "it stays Processing so that it can be retried.",
                outcome.Status,
                document.Id);
            return false;
        }
    }

    private (ITextChunker Chunker, int MaxTokensPerChunk, int OverlapTokens) ResolveChunking(
        ChunkingOptions? options,
        string tenantId,
        DefaultRagService? embedder)
    {
        if (options is null)
        {
            // Preserve the legacy 50-token overlap where the configured budget permits it, but never pass an invalid
            // overlap to a chunker when a host intentionally uses a smaller default chunk size.
            return (
                _defaultChunker,
                _defaultMaxTokensPerChunk,
                Math.Min(50, Math.Max(0, _defaultMaxTokensPerChunk - 1)));
        }

        options.Validate();
        var chunker = _chunkerFactory?.Create(options, tenantId, embedder?.Embedder, embedder?.EmbeddingModuleName)
            ?? throw new InvalidOperationException(
                "Chunking options require an IChunkerFactory to be configured.");
        return (chunker, options.MaxTokensPerChunk, options.OverlapTokens);
    }

    /// <summary>Renews the claim (compare-and-set) and records progress; throws when the claim is lost. No-op without a claim.</summary>
    private async ValueTask RenewClaimAsync(
        RagDocumentRecord document,
        int chunksDone,
        CancellationToken cancellationToken)
    {
        if (document.ClaimedBy is null)
        {
            return;
        }

        var renewed = await _catalog.RenewClaimAsync(
            document.Id,
            document.TenantId,
            document.ClaimedBy,
            _time.GetUtcNow() + _claimLease,
            chunksDone,
            cancellationToken);
        if (!renewed)
        {
            throw new IngestionClaimLostException(document.Id);
        }
    }

    private async ValueTask<RagDocumentRecord> RecordChunksTotalAsync(
        RagDocumentRecord document,
        int chunksTotal,
        CancellationToken cancellationToken)
    {
        if (document.ClaimedBy is null)
        {
            if (document.PendingChunkIds is not null)
            {
                await _catalog.UpsertDocumentAsync(document, cancellationToken);
            }

            return document;
        }

        // Guard first (the renewal is the compare-and-set), then write the record with the new total and lease.
        await RenewClaimAsync(document, 0, cancellationToken);
        var updated = document with
        {
            ChunksTotal = chunksTotal,
            ChunksDone = 0,
            ClaimExpiresAt = _time.GetUtcNow() + _claimLease,
            UpdatedAt = _time.GetUtcNow()
        };
        await _catalog.UpsertDocumentAsync(updated, cancellationToken);
        return updated;
    }

    private async Task CompensateAsync(
        RagCollectionRecord collection,
        RagDocumentRecord document,
        string tenantId,
        string[] chunkIds)
    {
        // One filtered delete removes whatever batches reached the vector store before the failure.
        try
        {
            var vectorStore = await _resolveVectorStore(tenantId, CancellationToken.None);
            await vectorStore.DeleteByFilterAsync(
                collection.VectorStoreName,
                new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = document.Id.ToString() },
                CancellationToken.None);
        }
        catch (Exception compensationException)
        {
            _logger.LogWarning(
                compensationException,
                "Failed to compensate the vector chunks of document {DocumentId} after an indexing " +
                "failure; they may be orphaned in the vector store.",
                document.Id);
        }

        await DeleteKeywordEntriesAsync(collection, document, chunkIds, byDocument: true);
    }

    /// <summary>
    /// Removes only the chunks of this attempt, by id. Used when the claim is lost: the filtered delete by document id would
    /// also remove the chunks of the attempt that owns the document now.
    /// </summary>
    private async Task CompensateWrittenChunksAsync(
        RagCollectionRecord collection,
        RagDocumentRecord document,
        string[] chunkIds)
    {
        try
        {
            var vectorStore = await _resolveVectorStore(document.TenantId, CancellationToken.None);
            foreach (var chunkId in chunkIds)
            {
                await vectorStore.DeleteAsync(collection.VectorStoreName, chunkId, CancellationToken.None);
            }
        }
        catch (Exception compensationException)
        {
            _logger.LogWarning(
                compensationException,
                "Failed to remove the chunks that an ingestion of document {DocumentId} wrote before it lost its claim; " +
                "they may be orphaned in the vector store.",
                document.Id);
        }

        await DeleteKeywordEntriesAsync(collection, document, chunkIds);
    }

    /// <summary>
    /// Chunk ids are derived from what is stored, so whoever took the document over may be writing the very same ids. Nothing
    /// is removed while the new owner indexes the same version; otherwise only the ids its record does not name.
    /// </summary>
    private async Task CompensateAfterLostClaimAsync(
        RagCollectionRecord collection,
        RagDocumentRecord document,
        string[] chunkIds)
    {
        RagDocumentRecord? current;
        try
        {
            current = await _catalog.GetDocumentAsync(document.Id, document.TenantId, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Failed to read document {DocumentId} after its ingestion claim was lost; the chunks of this attempt are left to the next one.",
                document.Id);
            return;
        }

        if (current is not null && current.Status != RagDocumentStatus.Deleting)
        {
            if (current.Status == RagDocumentStatus.Processing && HasSameChunkPlan(current, document))
            {
                return;
            }

            chunkIds = [.. chunkIds
                .Except(current.ChunkIds)
                .Except(current.PendingChunkIds ?? [])
                .Except(current.PreviousVersion?.ChunkIds ?? [])];
        }

        if (chunkIds.Length > 0)
        {
            await CompensateWrittenChunksAsync(collection, document, chunkIds);
        }
    }

    private static bool HasSameChunkPlan(RagDocumentRecord left, RagDocumentRecord right)
        => left.Content == right.Content
            && left.Title == right.Title
            && left.Description == right.Description
            && left.Importance == right.Importance
            && left.FileName == right.FileName
            && left.Tags.SequenceEqual(right.Tags, StringComparer.Ordinal);

    /// <summary>
    /// The id of a chunk: a UUID made from everything its stored point holds (document, position, text, metadata and the module
    /// that embeds it), so that writing the same chunk again finds the same point.
    /// </summary>
    private static string ChunkId(
        Guid documentId,
        int index,
        string? embeddingModule,
        string content,
        IDictionary<string, object> metadata)
    {
        var parts = new List<string?> { documentId.ToString(), index.ToString(CultureInfo.InvariantCulture), embeddingModule, content };
        foreach (var (key, value) in metadata.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            parts.Add(key);
            parts.Add(Convert.ToString(value, CultureInfo.InvariantCulture));
        }

        var bytes = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)).AsSpan(0, 16);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true).ToString();
    }

    /// <summary>The planned chunks the store already holds. A store that cannot be read holds none as far as this attempt knows.</summary>
    private async ValueTask<HashSet<string>> ReadStoredIdsAsync(
        IVectorStore store,
        RagCollectionRecord collection,
        RagDocumentRecord document,
        string[] chunkIds,
        CancellationToken cancellationToken)
    {
        var stored = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var batch in chunkIds.Chunk(ChunkReadBatchSize))
            {
                var points = await store.GetPointsAsync(collection.VectorStoreName, batch, includeVectors: false, cancellationToken);
                stored.UnionWith(points.Select(point => point.Id));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Failed to read the stored chunks of document {DocumentId}; all of them are embedded.",
                document.Id);
            stored.Clear();
        }

        return stored;
    }

    /// <summary>
    /// Writes the chunks of an update whose embedded text the previous version already has, with its vectors and the new
    /// metadata, so that only changed text is embedded. Returns the ids written.
    /// </summary>
    private async ValueTask<HashSet<string>> CopyUnchangedVectorsAsync(
        IVectorStore store,
        RagCollectionRecord collection,
        RagDocumentRecord previous,
        string? embeddingModel,
        IReadOnlyList<RagDocument> planned,
        CancellationToken cancellationToken)
    {
        var copied = new HashSet<string>(StringComparer.Ordinal);
        // Without a model name two vectors cannot be known to be comparable.
        if (string.IsNullOrWhiteSpace(embeddingModel) || planned.Count == 0)
        {
            return copied;
        }

        try
        {
            var vectors = new Dictionary<string, ReadOnlyMemory<float>>(StringComparer.Ordinal);
            foreach (var batch in previous.ChunkIds.Chunk(ChunkReadBatchSize))
            {
                var points = await store.GetPointsAsync(collection.VectorStoreName, batch, includeVectors: true, cancellationToken);
                foreach (var point in points)
                {
                    if (point.Vector is { Length: > 0 } vector
                        && point.Metadata.TryGetValue(RagMetadataKeys.EmbeddingModel, out var model)
                        && model?.ToString() == embeddingModel
                        && point.Metadata.TryGetValue(RagMetadataKeys.Content, out var content))
                    {
                        vectors[DefaultRagService.BuildEmbeddingInput(content?.ToString() ?? string.Empty, point.Metadata)] = vector;
                    }
                }
            }

            var records = new List<VectorRecord>();
            foreach (var chunk in planned)
            {
                if (vectors.TryGetValue(DefaultRagService.BuildEmbeddingInput(chunk.Content, chunk.Metadata), out var vector))
                {
                    records.Add(DefaultRagService.ToRecord(chunk, vector));
                }
            }

            foreach (var batch in records.Chunk(EmbeddingBatchSize))
            {
                await store.UpsertAsync(collection.VectorStoreName, batch, cancellationToken);
                copied.UnionWith(batch.Select(record => record.Id));
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Failed to reuse the vectors of the previous version of document {DocumentId}; the rest is embedded.",
                previous.Id);
        }

        return copied;
    }

    private async ValueTask<string?> IndexKeywordEntriesAsync(
        RagCollectionRecord collection,
        RagDocumentRecord document,
        TextChunk[] chunks,
        string[] chunkIds,
        CancellationToken token)
    {
        if (_keywordBackend is null)
        {
            return null;
        }

        try
        {
            foreach (var batch in Enumerable.Range(0, chunks.Length).Chunk(KeywordBatchSize))
            {
                await _keywordBackend.IndexBatchAsync(
                    collection.VectorStoreName,
                    [.. batch.Select(index => new KeywordIndexEntry(
                        chunkIds[index], chunks[index].Content, CreateMetadata(document, chunks[index], index)))],
                    token);
            }

            return null;
        }
        catch (Exception exception) when (!IsStoppingFailure(exception) && !token.IsCancellationRequested)
        {
            _logger.LogWarning(
                exception,
                "The keyword index of document {DocumentId} could not be written; the document stays searchable by vector with the {Warning} warning.",
                document.Id,
                KeywordIncompleteWarning);
            // No half-written keyword index: the document is reported as incomplete, so its entries are removed (best effort).
            await DeleteKeywordEntriesAsync(collection, document, chunkIds, byDocument: true);
            return KeywordIncompleteWarning;
        }
    }

    private async Task DeleteKeywordEntriesAsync(
        RagCollectionRecord collection,
        RagDocumentRecord document,
        string[] chunkIds,
        bool byDocument = false)
    {
        if (_keywordBackend is null)
        {
            return;
        }

        // Only a compensation that owns the document removes every entry of it: an attempt that lost its claim removes its own chunk
        // ids and leaves the entries of the attempt that holds the document now.
        if (byDocument)
        {
            try
            {
                await _keywordBackend.DeleteByDocumentAsync(collection.VectorStoreName, document.Id.ToString(), CancellationToken.None);
            }
            catch (NotSupportedException)
            {
                // A backend written before the delete by document existed: the chunk ids of the attempt are all that can be removed.
            }
            catch (Exception compensationException)
            {
                _logger.LogWarning(
                    compensationException,
                    "Failed to remove the keyword entries of document {DocumentId} after an indexing failure; " +
                    "they may be orphaned in the keyword backend.",
                    document.Id);
            }
        }

        foreach (var chunkId in chunkIds)
        {
            try
            {
                await _keywordBackend.DeleteAsync(collection.VectorStoreName, chunkId, CancellationToken.None);
            }
            catch (Exception compensationException)
            {
                _logger.LogWarning(
                    compensationException,
                    "Failed to compensate chunk {ChunkId} for document {DocumentId} after an indexing " +
                    "failure; it may be orphaned in the keyword backend.",
                    chunkId,
                    document.Id);
            }
        }
    }

    /// <summary>
    /// Indexes the document into the graph store and returns the warning to keep on the document, or null. The graph store is
    /// resolved first: a tenant without one pays for no extraction. Entity extraction is best effort (the vectors are
    /// already written and usable): a failure keeps the document <c>Ready</c> with <see cref="RagDocumentRecord.Warning"/> set
    /// to <see cref="GraphIncompleteWarning"/>. Budget and configuration errors keep their category and stop the ingestion,
    /// and so does any failure when <see cref="RagIngestionOptions.FailDocumentOnEntityExtractionError"/> is on.
    /// </summary>
    private async ValueTask<string?> IndexGraphDocumentAsync(
        RagDocumentRecord document,
        IReadOnlyList<TextChunk> chunks,
        CancellationToken cancellationToken,
        bool replacing = false)
    {
        // The usage scope of RunAsync (tenant, requesting user, module "rag", collection name) is inherited by the extraction
        // calls, so embedding and entity-extraction rows of one document carry the same collection label.
        IGraphDocumentStore graphStore;
        try
        {
            (graphStore, _) = await _resolveGraphStores(document.TenantId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Failed to resolve the document graph store for document {DocumentId}; vector indexing succeeded.",
                document.Id);
            return GraphIncompleteWarning;
        }

        if (graphStore is NullGraphDocumentStore)
        {
            return null;
        }

        var (graphChunks, warning) = await ExtractGraphChunksAsync(document, chunks, cancellationToken);
        try
        {
            if (replacing)
            {
                // The graph of the previous text goes only now, once the new chunks and entities exist.
                await graphStore.DeleteDocumentAsync(document.TenantId, document.Id, cancellationToken);
            }

            await graphStore.IndexDocumentAsync(
                new GraphDocument(
                    document.Id,
                    document.TenantId,
                    document.Title,
                    document.FileName,
                    graphChunks)
                {
                    CollectionId = document.CollectionId
                },
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Failed to index document {DocumentId} into the document graph; vector indexing succeeded.",
                document.Id);
            warning = GraphIncompleteWarning;
        }

        return warning;
    }

    /// <summary>Chunk ids read from the vector store per call while the stored texts of a document are collected.</summary>
    private const int ChunkReadBatchSize = 100;

    /// <summary>
    /// Rebuilds only the knowledge graph of an indexed document, without embedding anything. The chunk texts come from the
    /// payload the vector store holds for the document's chunks (<see cref="RagMetadataKeys.Content"/>, written by the ingestion;
    /// the catalog keeps only the full document text and the chunk ids), read in the order of <see cref="RagDocumentRecord.ChunkIds"/>.
    /// Entities are extracted once over all chunks with the extractor of the ingestion, so the quality filter and the minimum-mentions
    /// rule of the document apply as they do there. The previous graph of the document is removed only after the extraction
    /// succeeded (a failed or over-budget extraction keeps what the graph already has), and just before the new one is written, so no
    /// node or edge is duplicated. The usage is attributed to <paramref name="requestedByUserId"/> and the collection name. Never
    /// throws for an extraction, store or budget failure (it is logged and reported as <see cref="GraphRebuildStatus.Failed"/>);
    /// only cancellation propagates.
    /// </summary>
    public async ValueTask<GraphRebuildOutcome> RebuildGraphAsync(
        RagCollectionRecord collection,
        RagDocumentRecord document,
        string? requestedByUserId,
        CancellationToken cancellationToken)
    {
        using var usageScope = ModelCallUsageScope.Begin(new ModelCallAttribution(
            document.TenantId, requestedByUserId, ModuleName: "rag", Collection: collection.Name));

        IGraphDocumentStore graphStore;
        try
        {
            (graphStore, _) = await _resolveGraphStores(document.TenantId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Graph rebuild of document {DocumentId} in tenant {TenantId} failed: the graph store could not be resolved.",
                document.Id,
                document.TenantId);
            return new GraphRebuildOutcome(GraphRebuildStatus.Failed, "The graph store could not be resolved.");
        }

        if (graphStore is NullGraphDocumentStore || _entityExtractor is null)
        {
            return new GraphRebuildOutcome(GraphRebuildStatus.NoGraphStore);
        }

        IReadOnlyList<TextChunk>? chunks;
        try
        {
            chunks = await ReadStoredChunksAsync(collection, document, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Graph rebuild of document {DocumentId} in tenant {TenantId} failed: the stored chunks could not be read.",
                document.Id,
                document.TenantId);
            return new GraphRebuildOutcome(GraphRebuildStatus.Failed, "The stored chunks could not be read.");
        }

        if (chunks is null)
        {
            return new GraphRebuildOutcome(
                GraphRebuildStatus.Failed,
                "The text of some chunks is not stored in the vector store; re-index the document.");
        }

        GraphChunk[] graphChunks;
        string? warning;
        try
        {
            (graphChunks, warning) = await ExtractGraphChunksAsync(document, chunks, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A spent budget, a missing provider or the strict extraction mode: the rebuild stops and the graph stays as it was.
            _logger.LogWarning(
                exception,
                "Graph rebuild of document {DocumentId} in tenant {TenantId} stopped: {ExceptionType}.",
                document.Id,
                document.TenantId,
                exception.GetType().Name);
            return new GraphRebuildOutcome(GraphRebuildStatus.Failed, "Entity extraction stopped.");
        }

        if (warning is not null)
        {
            // ExtractGraphChunksAsync logged the cause. Writing the entity-less chunks now would erase the graph the document has.
            return new GraphRebuildOutcome(GraphRebuildStatus.Failed, "Entity extraction failed.");
        }

        try
        {
            await graphStore.DeleteDocumentAsync(document.TenantId, document.Id, cancellationToken);
            await graphStore.IndexDocumentAsync(
                new GraphDocument(document.Id, document.TenantId, document.Title, document.FileName, graphChunks)
                {
                    CollectionId = document.CollectionId
                },
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Graph rebuild of document {DocumentId} in tenant {TenantId} failed while writing the graph.",
                document.Id,
                document.TenantId);
            return new GraphRebuildOutcome(GraphRebuildStatus.Failed, "The graph could not be written.");
        }

        return new GraphRebuildOutcome(GraphRebuildStatus.Rebuilt);
    }

    /// <summary>Chunks read back from the vector store after an ingestion: all of a small document, an even sample of a large one.</summary>
    internal const int PersistenceSampleSize = 16;

    /// <summary>Message start of the failure raised when the vector store does not hold the chunks that were just written.</summary>
    internal const string VectorsNotPersistedMessage = "The vector store did not keep the chunks that were just written";

    /// <summary>
    /// Reads a sample of the chunks of <paramref name="document"/> back from the vector store and throws a
    /// <see cref="LariErrorCategory.PersistenceFailed"/> failure that names the missing count when any is absent, so the attempt
    /// ends in the normal retry or Failed path instead of recording a Ready document without vectors.
    /// </summary>
    private async Task VerifyChunksPersistedAsync(
        RagCollectionRecord collection,
        RagDocumentRecord document,
        IReadOnlyList<string> chunkIds,
        CancellationToken cancellationToken)
    {
        var sample = chunkIds.Count <= PersistenceSampleSize
            ? chunkIds
            : Enumerable.Range(0, PersistenceSampleSize)
                .Select(step => chunkIds[(int)((long)step * (chunkIds.Count - 1) / (PersistenceSampleSize - 1))])
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        var vectorStore = await _resolveVectorStore(document.TenantId, cancellationToken);
        var found = (await vectorStore.GetPointsAsync(collection.VectorStoreName, sample, includeVectors: false, cancellationToken))
            .Select(point => point.Id)
            .ToHashSet(StringComparer.Ordinal);
        var missing = sample.Count(chunkId => !found.Contains(chunkId));
        if (missing > 0)
        {
            throw new LariException(
                LariErrorCategory.PersistenceFailed,
                $"{VectorsNotPersistedMessage}: {missing} of {sample.Count} chunks read back from collection '{collection.VectorStoreName}' are missing. " +
                "Check that the vector store persists its data (an in-memory store loses it on restart).");
        }
    }

    /// <summary>
    /// The texts of the document's chunks as the vector store holds them, in chunk order, or null when the payload of some chunk
    /// has no text (a point removed, or a store that kept no payload).
    /// </summary>
    private async Task<IReadOnlyList<TextChunk>?> ReadStoredChunksAsync(
        RagCollectionRecord collection,
        RagDocumentRecord document,
        CancellationToken cancellationToken)
    {
        if (document.ChunkIds.Count == 0)
        {
            return null;
        }

        var vectorStore = await _resolveVectorStore(document.TenantId, cancellationToken);
        var points = new Dictionary<string, IDictionary<string, object>>(StringComparer.Ordinal);
        foreach (var batch in document.ChunkIds.Chunk(ChunkReadBatchSize))
        {
            foreach (var point in await vectorStore.GetPointsAsync(collection.VectorStoreName, batch, includeVectors: false, cancellationToken))
            {
                points[point.Id] = point.Metadata;
            }
        }

        var chunks = new List<TextChunk>(document.ChunkIds.Count);
        foreach (var chunkId in document.ChunkIds)
        {
            if (!points.TryGetValue(chunkId, out var metadata)
                || !metadata.TryGetValue(RagMetadataKeys.Content, out var content)
                || content?.ToString() is not { } text
                || string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var chunkMetadata = new Dictionary<string, object>();
            foreach (var key in new[] { RagMetadataKeys.SectionPath, RagMetadataKeys.BlockTypes })
            {
                if (metadata.TryGetValue(key, out var value) && value?.ToString() is { Length: > 0 } valueText)
                {
                    chunkMetadata[key] = valueText;
                }
            }

            chunks.Add(new TextChunk(text, 0, chunkMetadata));
        }

        return chunks;
    }

    private async Task<(GraphChunk[] Chunks, string? Warning)> ExtractGraphChunksAsync(
        RagDocumentRecord document,
        IReadOnlyList<TextChunk> chunks,
        CancellationToken cancellationToken)
    {
        // The extractor sees the whole document: it skips chunks without prose, batches several chunks per model call
        // (calls run with a small degree of parallelism) and keeps only entities that carry signal for the document.
        IReadOnlyList<IReadOnlyList<GraphEntity>>? extracted = null;
        string? warning = null;
        try
        {
            if (_entityExtractor is not null)
            {
                extracted = await _entityExtractor.ExtractDocumentAsync(
                    chunks.Select(chunk => chunk.Content).ToArray(),
                    document.TenantId,
                    IngestionParallelism,
                    cancellationToken);
            }
        }
        catch (SupportingCallBlockedException blocked)
        {
            // A used-up budget blocks the extraction before its call is made: best effort, like any extraction failure,
            // but without the failure counter or a retry. The document stays indexed and carries graph_incomplete.
            _logger.LogWarning(
                "Entity extraction of document {DocumentId} in tenant {TenantId} was skipped because a budget is used up ({Reason}); the document stays indexed without entities.",
                document.Id,
                document.TenantId,
                blocked.Reason);
            warning = GraphIncompleteWarning;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LariDiagnostics.RagEntityExtractionFailedCounter.Add(1);
            if (IsStoppingFailure(exception))
            {
                // A spent budget or a missing configuration is not a flaky extraction: keep the category so that the
                // ingestion stops, is not retried and reports the cause.
                _logger.LogWarning(
                    "Entity extraction of document {DocumentId} in tenant {TenantId} stopped the ingestion: {ExceptionType}.",
                    document.Id,
                    document.TenantId,
                    exception.GetType().Name);
                throw;
            }

            if (_failDocumentOnExtractionError)
            {
                _logger.LogError(
                    exception,
                    "Entity extraction failed for document {DocumentId} in tenant {TenantId}; the ingestion fails.",
                    document.Id,
                    document.TenantId);
                throw new EntityExtractionFailedException(exception);
            }

            _logger.LogWarning(
                exception,
                "Entity extraction failed for document {DocumentId} in tenant {TenantId}; the document stays indexed without entities.",
                document.Id,
                document.TenantId);
            warning = GraphIncompleteWarning;
        }

        if (extracted is not null)
        {
            var kept = extracted.Sum(static entities => (long)entities.Count);
            if (kept > 0)
            {
                LariDiagnostics.RagGraphEntitiesCounter.Add(kept);
            }
        }

        var graphChunks = chunks
            .Select((chunk, index) => new GraphChunk(
                $"{document.Id}-{index}",
                index,
                chunk.Content,
                ReadMetadata(chunk, RagMetadataKeys.SectionPath),
                ReadMetadata(chunk, RagMetadataKeys.BlockTypes),
                extracted?[index]))
            .ToArray();
        return (graphChunks, warning);
    }

    /// <summary>Failures of entity extraction that end the ingestion even in best-effort mode.</summary>
    private static bool IsStoppingFailure(Exception exception)
        => exception is LariException { Category: LariErrorCategory.BudgetExceeded }
            or ModuleNotEnabledException
            or ModuleNotConfiguredException;

    private static Dictionary<string, object> WithEmbeddingModel(Dictionary<string, object> metadata, string? embeddingModel)
    {
        if (!string.IsNullOrWhiteSpace(embeddingModel))
        {
            metadata[RagMetadataKeys.EmbeddingModel] = embeddingModel;
        }

        return metadata;
    }

    private static Dictionary<string, object> CreateMetadata(
        RagDocumentRecord document,
        TextChunk chunk,
        int chunkIndex)
    {
        var metadata = new Dictionary<string, object>
        {
            [RagMetadataKeys.DocumentId] = document.Id.ToString(),
            [RagMetadataKeys.CollectionId] = document.CollectionId.ToString(),
            [RagMetadataKeys.Title] = document.Title,
            [RagMetadataKeys.Description] = document.Description,
            [RagMetadataKeys.Tags] = string.Join(", ", document.Tags),
            [RagMetadataKeys.Importance] = document.Importance,
            [RagMetadataKeys.FileName] = document.FileName,
            [RagMetadataKeys.ChunkIndex] = chunkIndex
        };

        if (ReadMetadata(chunk, RagMetadataKeys.SectionPath) is { } sectionPath)
        {
            metadata[RagMetadataKeys.SectionPath] = sectionPath;
        }
        if (ReadMetadata(chunk, RagMetadataKeys.BlockTypes) is { } blockTypes)
        {
            metadata[RagMetadataKeys.BlockTypes] = blockTypes;
        }

        AddLocation(metadata, document, chunk);
        return metadata;
    }

    /// <summary>
    /// Copies the source location of a chunk into its stored metadata as integers. The character range comes from the
    /// chunker (offsets into <c>document.Content</c>); the pages come from the chunker when it knows them, otherwise from
    /// the page spans recorded with the document. A format without pages, or a chunker that reports no range, simply adds
    /// fewer keys.
    /// </summary>
    private static void AddLocation(Dictionary<string, object> metadata, RagDocumentRecord document, TextChunk chunk)
    {
        var location = RagChunkLocation.FromMetadata(chunk.Metadata);
        var pageStart = location.PageStart;
        var pageEnd = location.PageEnd;
        if (pageStart is null && location.CharStart is { } start)
        {
            var last = Math.Max(start, (location.CharEnd ?? start + 1) - 1);
            pageStart = RagChunkLocation.PageAt(document.PageSpans, start);
            pageEnd = RagChunkLocation.PageAt(document.PageSpans, last) ?? pageStart;
        }

        if (pageStart is { } firstPage)
        {
            metadata[RagMetadataKeys.PageStart] = firstPage;
            metadata[RagMetadataKeys.PageEnd] = pageEnd ?? firstPage;
        }

        if (location.CharStart is { } charStart && location.CharEnd is { } charEnd)
        {
            metadata[RagMetadataKeys.CharStart] = charStart;
            metadata[RagMetadataKeys.CharEnd] = charEnd;
        }
    }

    private static string? ReadMetadata(TextChunk chunk, string key)
    {
        if (chunk.Metadata is not null
            && chunk.Metadata.TryGetValue(key, out var value)
            && value is not null)
        {
            return value switch
            {
                string text => text,
                IEnumerable<string> values => string.Join(", ", values),
                _ => value.ToString()
            };
        }
        return null;
    }

    /// <summary>
    /// Renews the claim at a third of the lease while the attempt runs, because keyword indexing and entity extraction can
    /// outlast the lease between two batches. A renewal that finds the claim lost cancels <see cref="Token"/>, which stops
    /// the attempt.
    /// </summary>
    private sealed class ClaimKeepAlive : IAsyncDisposable
    {
        private readonly RagIngestionRunner _runner;
        private readonly RagDocumentRecord _document;
        private readonly CancellationTokenSource _cancellation;
        private readonly Task _loop;
        private int _chunksDone;
        private int _lost;

        public ClaimKeepAlive(RagIngestionRunner runner, RagDocumentRecord document, CancellationToken cancellationToken)
        {
            _runner = runner;
            _document = document;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _loop = Task.Run(RunAsync, CancellationToken.None);
        }

        public CancellationToken Token => _cancellation.Token;

        public bool ClaimLost => Volatile.Read(ref _lost) == 1;

        public void Report(int chunksDone) => Volatile.Write(ref _chunksDone, chunksDone);

        public async ValueTask DisposeAsync()
        {
            await _cancellation.CancelAsync();
            await _loop;
            _cancellation.Dispose();
        }

        private async Task RunAsync()
        {
            var interval = _runner._claimLease / 3;
            if (interval <= TimeSpan.Zero)
            {
                return;
            }

            using var timer = new PeriodicTimer(interval, _runner._time);
            try
            {
                while (await timer.WaitForNextTickAsync(_cancellation.Token))
                {
                    try
                    {
                        var renewed = await _runner._catalog.RenewClaimAsync(
                            _document.Id,
                            _document.TenantId,
                            _document.ClaimedBy!,
                            _runner._time.GetUtcNow() + _runner._claimLease,
                            Volatile.Read(ref _chunksDone),
                            _cancellation.Token);
                        if (!renewed)
                        {
                            Volatile.Write(ref _lost, 1);
                            await _cancellation.CancelAsync();
                            return;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        // A transient catalog error: the next tick tries again; if the lease runs out meanwhile, the next
                        // renewal reports the claim as lost.
                        _runner._logger.LogWarning(
                            exception,
                            "Renewing the ingestion claim of document {DocumentId} failed; it is retried.",
                            _document.Id);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // The attempt finished or was cancelled.
            }
        }
    }
}
