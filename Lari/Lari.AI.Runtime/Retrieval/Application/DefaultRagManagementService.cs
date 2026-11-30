using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Text;

namespace Lari.AI.Runtime.Retrieval.Application;

/// <summary>
/// The default <see cref="IRagManagementService"/>: manages the collections and documents of a tenant, and indexes and searches them. Disposing it releases its resources.
/// </summary>
public sealed class DefaultRagManagementService : IRagManagementService, IDisposable
{
    private readonly IRagCatalogStore _catalog;
    private readonly IVectorStore _vectorStore;
    private readonly IRagService _rag;
    private readonly int _defaultEmbeddingDimensions;
    private readonly IModuleRegistry? _moduleRegistry;
    /// <summary>Cleanup tasks processed per tenant and reconciler pass.</summary>
    internal const int CleanupBatchSize = 50;

    /// <summary>A cleanup task that failed this many times is kept for an operator and no longer retried.</summary>
    internal const int MaxCleanupAttempts = 20;

    /// <summary>
    /// A <see cref="RagCleanupTaskKind.CollectionProvision"/> task that has not failed yet may belong to a create that is
    /// still running (the vector collection exists, the catalog row is not written yet), so it is left alone this long.
    /// </summary>
    internal static readonly TimeSpan ProvisionGracePeriod = TimeSpan.FromMinutes(5);

    private readonly IRagCleanupStore? _cleanupStore;

    private readonly bool _allowProcessLocalKeywordIndex;
    private readonly ConcurrentDictionary<Guid, byte> _processLocalKeywordWarned = new();
    private readonly ConcurrentDictionary<Guid, byte> _noUsableSourceWarned = new();
    private readonly IModuleEnablementStore? _moduleEnablementStore;
    private readonly IVectorStoreResolver? _vectorStoreResolver;
    private readonly IRagServiceFactory? _ragServiceFactory;
    private readonly IGraphDocumentStore _graphDocumentStore;
    private readonly IEntityExtractor? _entityExtractor;
    private readonly RagIngestionRunner _runner;
    private readonly IQueryLogStore _queryLogStore;
    private readonly IRagSearchConfigResolver? _configResolver;
    private readonly IChunkerFactory? _chunkerFactory;
    private readonly IKeywordRetrievalBackend? _keywordBackend;
    private readonly IGraphRetrievalBackend? _graphBackend;
    private readonly IGraphStoreResolver? _graphStoreResolver;
    private readonly IHybridRetrievalComponentFactory? _hybridComponentFactory;
    private readonly IQueryExpander? _queryExpander;
    private readonly IChatClientProvider? _chatClientProvider;
    private readonly ILogger<DefaultRagManagementService> _logger;
    private readonly RagIngestionOptions _ingestionOptions;
    private readonly RagIngestionSignal? _ingestionSignal;
    private readonly TimeProvider _time;

    /// <summary>Identifies this instance as the holder of ingestion claims; unique per process and instance.</summary>
    private readonly string _workerId = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    /// <summary>Whether the catalog implements the ingestion claim; probed once (null = not probed yet).</summary>
    private bool? _catalogSupportsClaims;

    /// <summary>The knowledge-graph rebuilds this instance runs in the background, by document id (see <see cref="RebuildGraphAsync"/>).</summary>
    private readonly ConcurrentDictionary<Guid, Task> _graphRebuilds = new();

    /// <summary>Cancelled when the service is disposed (host shutdown): a running rebuild stops and its marker expires.</summary>
    private readonly CancellationTokenSource _shutdown = new();

    /// <summary>Stops the background graph rebuilds of this instance.</summary>
    public void Dispose()
    {
        try
        {
            _shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }
    }

    /// <summary>
    /// Creates the service; embeddings have <paramref name="defaultEmbeddingDimensions"/> dimensions and chunks at most <paramref name="maxTokensPerChunk"/> tokens unless a collection says otherwise.
    /// </summary>
    public DefaultRagManagementService(
        IRagCatalogStore catalog,
        IVectorStore vectorStore,
        IRagService rag,
        ITextChunker chunker,
        int defaultEmbeddingDimensions = 1536,
        int maxTokensPerChunk = 500,
        IModuleRegistry? moduleRegistry = null,
        IModuleEnablementStore? moduleEnablementStore = null,
        IActiveVectorStoreProvider? activeVectorStoreProvider = null,
        IVectorStoreResolver? vectorStoreResolver = null,
        IRagServiceFactory? ragServiceFactory = null,
        ILogger<DefaultRagManagementService>? logger = null,
        IGraphDocumentStore? graphDocumentStore = null,
        IEntityExtractor? entityExtractor = null,
        IQueryLogStore? queryLogStore = null,
        IRagSearchConfigResolver? configResolver = null,
        IChunkerFactory? chunkerFactory = null,
        IKeywordRetrievalBackend? keywordBackend = null,
        IGraphRetrievalBackend? graphBackend = null,
        IHybridRetrievalComponentFactory? hybridComponentFactory = null,
        IQueryExpander? queryExpander = null,
        IGraphStoreResolver? graphStoreResolver = null,
        bool allowProcessLocalKeywordIndex = false,
        IRagCleanupStore? cleanupStore = null,
        IChatClientProvider? chatClientProvider = null,
        RagIngestionOptions? ingestionOptions = null,
        TimeProvider? timeProvider = null,
        RagIngestionSignal? ingestionSignal = null,
        IModelCallUsageRecorder? usageRecorder = null)
    {
        _ingestionSignal = ingestionSignal;
        _ingestionOptions = ingestionOptions ?? new RagIngestionOptions();
        _time = timeProvider ?? TimeProvider.System;
        _chatClientProvider = chatClientProvider;
        _allowProcessLocalKeywordIndex = allowProcessLocalKeywordIndex;
        _cleanupStore = cleanupStore;
        _catalog = catalog;
        _vectorStore = vectorStore;
        _rag = rag;
        _defaultEmbeddingDimensions = defaultEmbeddingDimensions;
        _moduleRegistry = moduleRegistry;
        _moduleEnablementStore = moduleEnablementStore;
        _vectorStoreResolver = vectorStoreResolver;
        _ragServiceFactory = ragServiceFactory;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DefaultRagManagementService>.Instance;
        _graphDocumentStore = graphDocumentStore ?? new NullGraphDocumentStore();
        _entityExtractor = entityExtractor;
        _queryLogStore = queryLogStore ?? new NullQueryLogStore();
        _configResolver = configResolver;
        _chunkerFactory = chunkerFactory;
        _keywordBackend = keywordBackend;
        _graphBackend = graphBackend;
        _graphStoreResolver = graphStoreResolver;
        _hybridComponentFactory = hybridComponentFactory;
        _queryExpander = queryExpander;
        _runner = new RagIngestionRunner(
            catalog,
            chunker,
            maxTokensPerChunk,
            chunkerFactory,
            keywordBackend,
            entityExtractor,
            ResolveStoreAsync,
            ResolveVectorStoreAsync,
            ResolveGraphStoresAsync,
            (collection, document, token) => DeleteChunksAsync(collection, document, document.TenantId, token),
            _logger,
            _ingestionOptions.Lease,
            _time,
            _ingestionOptions.FailDocumentOnEntityExtractionError,
            usageRecorder);
    }

    /// <summary>The ingestion pipeline that the add and update calls run; exposed to tests that retry a persisted record.</summary>
    internal RagIngestionRunner Runner => _runner;

    /// <summary>Resolves only the vector store, for calls that never embed text.</summary>
    private async ValueTask<IVectorStore> ResolveVectorStoreAsync(string tenantId, CancellationToken cancellationToken)
        => _vectorStoreResolver is null
            ? _vectorStore
            : await _vectorStoreResolver.ResolveAsync(tenantId, "retrieval", cancellationToken);

    /// <summary>
    /// Resolves the vector store and RAG service that should back this
    /// call for <paramref name="tenantId"/>. Falls back to the fields
    /// injected at startup (today's behavior) whenever no resolver/factory
    /// pair was supplied, or the resolver returns the same default store —
    /// this is what closes the gap described in
    /// Previously
    /// <see cref="IActiveVectorStoreProvider"/> was computed but never
    /// consumed here.
    /// </summary>
    private async ValueTask<(IVectorStore VectorStore, IRagService Rag)> ResolveStoreAsync(
        string tenantId,
        string? embeddingModuleName = null,
        RagCollectionRecord? collection = null,
        CancellationToken cancellationToken = default)
    {
        var vectorStore = _vectorStoreResolver is null
            ? _vectorStore
            : await _vectorStoreResolver.ResolveAsync(tenantId, "retrieval", cancellationToken);
        // The embedder that produced the vector is only known once the service is built (a collection that pins no module uses the
        // host default module, or the host generator when the tenant has not enabled it), so the wrapper reads its name lazily.
        var embedder = string.IsNullOrWhiteSpace(embeddingModuleName) ? "the host embedding generator" : embeddingModuleName;
        if (collection is not null)
        {
            // A vector of another length than the collection's size is refused here with both sizes named, instead of the
            // vector store's own error at the first document.
            vectorStore = new CollectionDimensionCheckedVectorStore(
                vectorStore,
                collection.VectorStoreName,
                collection.Name,
                collection.EmbeddingDimensions,
                () => embedder);
        }

        if (_ragServiceFactory is null)
        {
            return (vectorStore, _rag);
        }

        // Always build the service through the factory, also for the default store: the startup service has no tenant and
        // the default embedding generator, so it would ignore the collection's module and record no usage.
        var rag = await _ragServiceFactory.CreateAsync(
            vectorStore,
            tenantId,
            embeddingModuleName,
            cancellationToken);
        if (rag is DefaultRagService described)
        {
            embedder = described.EmbedderDescription;
        }

        return (vectorStore, rag);
    }

    /// <summary>
    /// Resolves the graph store + graph retrieval backend backing this
    /// call for <paramref name="tenantId"/> ("retrieval" capability). Falls
    /// back to the fields injected at startup whenever no resolver was
    /// supplied — same single-module-deployment guarantee as
    /// <see cref="ResolveStoreAsync"/>.
    /// </summary>
    private async ValueTask<(IGraphDocumentStore DocumentStore, IGraphRetrievalBackend? RetrievalBackend)> ResolveGraphStoresAsync(
        string tenantId,
        CancellationToken cancellationToken)
    {
        if (_graphStoreResolver is null)
        {
            return (_graphDocumentStore, _graphBackend);
        }

        var handle = await _graphStoreResolver.ResolveAsync(tenantId, "retrieval", cancellationToken);
        return (handle.DocumentStore, handle.RetrievalBackend);
    }

    /// <inheritdoc />
    public async ValueTask<RagCollectionRecord> CreateCollectionAsync(
        string tenantId,
        SaveRagCollectionCommand command,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        ValidateCollection(command);
        GuardKeywordBackendDurable(command.HybridSearch);
        await GuardEmbeddingModuleEnabledAsync(tenantId, command.EmbeddingModuleName, cancellationToken);
        var existing = await _catalog.ListCollectionsAsync(
            tenantId,
            cancellationToken);
        if (existing.Any(collection =>
                collection.Name.Equals(
                    command.Name.Trim(),
                    StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                "A collection with this name already exists in the tenant.");
        }

        var id = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var dimensions = command.EmbeddingDimensions
            ?? _defaultEmbeddingDimensions;
        var collection = new RagCollectionRecord
        {
            Id = id,
            TenantId = NormalizeTenant(tenantId),
            Name = command.Name.Trim(),
            Description = command.Description?.Trim() ?? string.Empty,
            VectorStoreName = BuildVectorStoreName(tenantId, command.Name, id),
            EmbeddingDimensions = dimensions,
            IsEnabled = command.IsEnabled,
            HybridConfig = command.HybridSearch,
            QueryLogEnabled = command.QueryLogEnabled ?? true,
            EmbeddingModuleName = NormalizeOptional(command.EmbeddingModuleName),
            EmbeddingModel = NormalizeOptional(command.EmbeddingModel),
            CreatedAt = now,
            UpdatedAt = now
        };

        // the Mongo catalog and the vector store
        // (Qdrant or another IVectorStore) are two separate systems with no
        // distributed transaction between them. If the catalog write fails or
        // the process crashes after the vector-store collection is created,
        // compensate by deleting it — otherwise it's an orphan with no catalog
        // record pointing at it, invisible to every catalog-driven operation
        // but still consuming storage.
        var vectorStore = await ResolveVectorStoreAsync(tenantId, cancellationToken);

        // The work record is written before the risky step and removed after success: a crash anywhere in between
        // leaves a CollectionProvision task that the reconciler resolves against the catalog.
        var provisionTask = new RagCleanupTask
        {
            Id = collection.Id,
            TenantId = collection.TenantId,
            Kind = RagCleanupTaskKind.CollectionProvision,
            CollectionId = collection.Id,
            VectorStoreName = collection.VectorStoreName,
            EmbeddingModuleName = collection.EmbeddingModuleName,
            CreatedAt = now,
            UpdatedAt = now
        };
        if (_cleanupStore is not null)
        {
            await _cleanupStore.EnqueueAsync(provisionTask, cancellationToken);
        }

        try
        {
            await vectorStore.CreateCollectionAsync(
                collection.VectorStoreName,
                dimensions,
                cancellationToken: cancellationToken);
        }
        catch (Exception createException)
        {
            // The vector collection may or may not exist now. Mark the task as failed once so the reconciler
            // does not wait for the in-flight grace period before it removes whatever was created.
            await FailCleanupTaskAsync(provisionTask, createException.Message);
            throw;
        }

        try
        {
            await _catalog.UpsertCollectionAsync(collection, cancellationToken);
        }
        catch (Exception exception)
        {
            try
            {
                await vectorStore.DeleteCollectionAsync(collection.VectorStoreName, CancellationToken.None);
                await CompleteCleanupTaskAsync(provisionTask);
            }
            catch (Exception compensationException)
            {
                _logger.LogWarning(
                    compensationException,
                    "Failed to compensate the vector-store collection {VectorStoreName} after the catalog write " +
                    "failed; a cleanup task keeps it for the reconciler.",
                    collection.VectorStoreName);
                await FailCleanupTaskAsync(provisionTask, compensationException.Message);
            }

            throw new InvalidOperationException(
                $"Failed to register RAG collection '{collection.Name}' in the catalog after creating its " +
                "vector store; the vector store collection was compensated (best-effort).", exception);
        }

        await CompleteCleanupTaskAsync(provisionTask);
        return collection;
    }

    /// <inheritdoc />
    public async ValueTask<RagCollectionRecord?> UpdateCollectionAsync(
        Guid id,
        string tenantId,
        SaveRagCollectionCommand command,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        ValidateCollection(command);
        GuardKeywordBackendDurable(command.HybridSearch);
        await GuardEmbeddingModuleEnabledAsync(tenantId, command.EmbeddingModuleName, cancellationToken);
        var existing = await _catalog.GetCollectionAsync(
            id,
            tenantId,
            cancellationToken);
        if (existing is null)
        {
            return null;
        }

        var duplicate = (await _catalog.ListCollectionsAsync(
                tenantId,
                cancellationToken))
            .Any(collection =>
                collection.Id != id
                && collection.Name.Equals(
                    command.Name.Trim(),
                    StringComparison.OrdinalIgnoreCase));
        if (duplicate)
        {
            throw new InvalidOperationException(
                "A collection with this name already exists in the tenant.");
        }

        if (command.EmbeddingDimensions is { } dimensions
            && dimensions != existing.EmbeddingDimensions)
        {
            throw new InvalidOperationException(
                "The embedding dimension cannot be changed after creation.");
        }

        var requestedModule = command.EmbeddingModuleName is null
            ? existing.EmbeddingModuleName
            : NormalizeOptional(command.EmbeddingModuleName);
        var requestedModel = command.EmbeddingModel is null
            ? existing.EmbeddingModel
            : NormalizeOptional(command.EmbeddingModel);
        if ((!string.Equals(requestedModule, existing.EmbeddingModuleName, StringComparison.Ordinal)
                || !string.Equals(requestedModel, existing.EmbeddingModel, StringComparison.Ordinal))
            && (await _catalog.ListDocumentsAsync(id, tenantId, cancellationToken)).Count > 0)
        {
            throw new RagEmbeddingChangeRefusedException(
                "The embedding module or model cannot be changed while the collection has documents. " +
                "Delete the documents or create a new collection and re-index.");
        }

        var updated = existing with
        {
            Name = command.Name.Trim(),
            Description = command.Description?.Trim() ?? string.Empty,
            IsEnabled = command.IsEnabled,
            HybridConfig = command.HybridSearch ?? existing.HybridConfig,
            QueryLogEnabled = command.QueryLogEnabled ?? existing.QueryLogEnabled,
            EmbeddingModuleName = command.EmbeddingModuleName is null
                ? existing.EmbeddingModuleName
                : NormalizeOptional(command.EmbeddingModuleName),
            EmbeddingModel = command.EmbeddingModel is null
                ? existing.EmbeddingModel
                : NormalizeOptional(command.EmbeddingModel),
            UpdatedAt = DateTimeOffset.UtcNow
        };
        await _catalog.UpsertCollectionAsync(updated, cancellationToken);
        return updated;
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteCollectionAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        var collection = await _catalog.GetCollectionAsync(
            id,
            tenantId,
            cancellationToken);
        if (collection is null)
        {
            return false;
        }

        // deleting the vector store collection
        // *before* the catalog record used to mean a crash in between left a
        // catalog entry pointing at a vector store collection that no longer
        // exists — every subsequent search against it would silently return
        // nothing forever, with no visible error. Deleting the catalog record
        // first makes the catalog (what every other operation checks) the
        // source of truth: once it's gone, the collection is gone from the
        // API's perspective, and a vector-store deletion failure afterward is
        // a storage leak (recoverable via cleanup), not a correctness bug users
        // can observe as "search silently returns nothing".
        // The catalog deletes the document records together with the collection, so they are read first: they
        // say which keyword and graph entries have to go.
        var documents = await _catalog.ListDocumentsAsync(id, tenantId, cancellationToken);

        // The cleanup task is written before the catalog row is dropped and only completed when every backend cleanup
        // succeeded; otherwise the reconciler repeats the (idempotent) cleanup. Without a cleanup store the steps
        // below stay best effort.
        var now = DateTimeOffset.UtcNow;
        var cleanupTask = new RagCleanupTask
        {
            Id = collection.Id,
            TenantId = collection.TenantId,
            Kind = RagCleanupTaskKind.CollectionDelete,
            CollectionId = collection.Id,
            VectorStoreName = collection.VectorStoreName,
            EmbeddingModuleName = collection.EmbeddingModuleName,
            DocumentChunks = documents
                .Select(document => new RagCleanupDocument(document.Id, document.ChunkIds.ToArray()))
                .ToArray(),
            CreatedAt = now,
            UpdatedAt = now
        };
        if (_cleanupStore is not null)
        {
            await _cleanupStore.EnqueueAsync(cleanupTask, cancellationToken);
        }

        bool catalogDeleted;
        try
        {
            catalogDeleted = await _catalog.DeleteCollectionAsync(
                id,
                tenantId,
                cancellationToken);
        }
        catch
        {
            // The catalog row may or may not be gone. A CollectionDelete task for a collection that still exists
            // would delete live data, so the task is withdrawn before the error is surfaced.
            await CompleteCleanupTaskAsync(cleanupTask);
            throw;
        }

        if (!catalogDeleted)
        {
            await CompleteCleanupTaskAsync(cleanupTask);
            return false;
        }

        var error = await RunCollectionCleanupAsync(cleanupTask, cancellationToken);
        if (error is null)
        {
            await CompleteCleanupTaskAsync(cleanupTask);
        }
        else
        {
            await FailCleanupTaskAsync(cleanupTask, error);
        }

        return true;
    }

    /// <summary>
    /// Removes the vector collection, keyword entries and graph documents a deleted collection left behind. Every
    /// step runs even when an earlier one failed (all of them are idempotent). Returns null when everything is gone,
    /// otherwise the failure text.
    /// </summary>
    private async ValueTask<string?> RunCollectionCleanupAsync(
        RagCleanupTask task,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        try
        {
            var vectorStore = await ResolveVectorStoreAsync(task.TenantId, cancellationToken);
            await vectorStore.DeleteCollectionAsync(task.VectorStoreName, cancellationToken);
        }
        catch (Exception exception) when (IsCleanupFailure(exception, cancellationToken))
        {
            _logger.LogWarning(
                exception,
                "Failed to delete vector-store collection {VectorStoreName} after its catalog record was removed; " +
                "the cleanup is retried by the reconciler when a cleanup store is registered.",
                task.VectorStoreName);
            errors.Add($"vector collection '{task.VectorStoreName}': {exception.Message}");
        }

        foreach (var document in task.DocumentChunks)
        {
            try
            {
                if (_keywordBackend is not null)
                {
                    foreach (var chunkId in document.ChunkIds)
                    {
                        await _keywordBackend.DeleteAsync(
                            task.VectorStoreName,
                            chunkId,
                            cancellationToken);
                    }
                }
            }
            catch (Exception exception) when (IsCleanupFailure(exception, cancellationToken))
            {
                _logger.LogWarning(
                    exception,
                    "Failed to delete keyword entries of document {DocumentId} after its collection was removed " +
                    "from the catalog; they are orphans until the cleanup is retried.",
                    document.DocumentId);
                errors.Add($"keyword entries of document {document.DocumentId}: {exception.Message}");
            }

            if (!await DeleteGraphDocumentAsync(task.TenantId, document.DocumentId, cancellationToken))
            {
                errors.Add($"graph document {document.DocumentId}");
            }
        }

        return errors.Count == 0 ? null : TruncateError(string.Join("; ", errors));
    }

    private static bool IsCleanupFailure(Exception exception, CancellationToken cancellationToken)
        => exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    private static string TruncateError(string error)
        => error.Length <= 500 ? error : error[..500];

    /// <summary>Removes the task after a successful step. A store failure only logs: the task is repeated safely.</summary>
    private async ValueTask CompleteCleanupTaskAsync(RagCleanupTask task)
    {
        if (_cleanupStore is null)
        {
            return;
        }

        try
        {
            await _cleanupStore.CompleteAsync(task.Id, task.TenantId, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Failed to complete cleanup task {TaskId} of tenant {TenantId}; the reconciler repeats it.",
                task.Id,
                task.TenantId);
        }
    }

    private async ValueTask FailCleanupTaskAsync(RagCleanupTask task, string error)
    {
        if (_cleanupStore is null)
        {
            return;
        }

        try
        {
            await _cleanupStore.RecordFailureAsync(task.Id, task.TenantId, TruncateError(error), CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Failed to record the failure of cleanup task {TaskId} of tenant {TenantId}.",
                task.Id,
                task.TenantId);
        }
    }

    /// <inheritdoc />
    public async ValueTask<RagDocumentRecord> AddDocumentAsync(
        Guid collectionId,
        string tenantId,
        SaveRagDocumentCommand command,
        CancellationToken cancellationToken = default)
        => await AddDocumentAsync(
            collectionId,
            tenantId,
            command,
            chunkingOptions: null,
            cancellationToken);

    /// <inheritdoc />
    public async ValueTask<RagDocumentRecord> AddDocumentAsync(
        Guid collectionId,
        string tenantId,
        SaveRagDocumentCommand command,
        ChunkingOptions? chunkingOptions,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        var collection = await GetEnabledCollectionAsync(
            collectionId,
            tenantId,
            cancellationToken);
        ValidateDocument(command);

        if (chunkingOptions is not null)
        {
            // Fail before anything is stored: the runner builds the chunker from the persisted options again.
            chunkingOptions.Validate();
            _ = _chunkerFactory?.Create(chunkingOptions, tenantId)
                ?? throw new InvalidOperationException(
                    "Chunking options require an IChunkerFactory to be configured.");
        }

        var now = DateTimeOffset.UtcNow;
        var document = new RagDocumentRecord(
            Guid.CreateVersion7(),
            NormalizeTenant(tenantId),
            collectionId,
            command.Title.Trim(),
            command.Description?.Trim() ?? string.Empty,
            NormalizeTags(command.Tags),
            Math.Clamp(command.Importance, 1, 5),
            command.FileName.Trim(),
            command.ContentType.Trim(),
            command.Content,
            RagDocumentStatus.Processing,
            [],
            null,
            now,
            now)
        {
            FileSizeBytes = command.FileSizeBytes ?? Encoding.UTF8.GetByteCount(command.Content),
            LineCount = command.LineCount ?? CountLogicalLines(command.Content),
            IndexingOptions = chunkingOptions,
            PageSpans = command.PageSpans,
            ContentHash = RagContentHash.Compute(command.Content),
            RequestedByUserId = ModelCallUsageScope.CurrentFor(NormalizeTenant(tenantId))?.UserId
        };

        // One document per content in a collection, for every caller (upload, text, import). Two requests that pass this
        // check together are stopped by the catalog's unique index on (collectionId, contentHash), which throws the same
        // exception.
        await EnsureNoDuplicateAsync(document.CollectionId, document.TenantId, document.ContentHash!, exceptDocumentId: null, cancellationToken);

        if (_ingestionOptions.BackgroundEnabled && await CatalogSupportsClaimsAsync(document.TenantId, cancellationToken))
        {
            // Background ingestion (Rag:Ingestion:Background): store the document Processing, unclaimed, with its content and
            // options, and let the recovery worker index it. Nothing touches the vector store in this request.
            await _catalog.UpsertDocumentAsync(document, cancellationToken);
            _ingestionSignal?.Notify();
            return document;
        }

        // The record is written already claimed, so a recovery worker can never pick it up between the write and a
        // separate claim call while this request is indexing it.
        document = await WithOwnClaimAsync(document, cancellationToken);
        await _catalog.UpsertDocumentAsync(document, cancellationToken);
        return await _runner.RunAsync(
            collection,
            document,
            progress: null,
            cancellationToken,
            cleanBeforeAttempt: false);
    }

    /// <inheritdoc />
    public async ValueTask<RagDocumentRecord?> UpdateDocumentAsync(
        Guid id,
        string tenantId,
        SaveRagDocumentCommand command,
        CancellationToken cancellationToken = default)
        => await UpdateDocumentAsync(id, tenantId, command, chunkingOptions: null, cancellationToken);

    /// <summary>
    /// Another document of the collection that already holds <paramref name="hash"/> throws
    /// <see cref="RagDuplicateDocumentException"/>, except a <c>Failed</c> one (no chunks to keep), which is deleted so its
    /// content can be uploaded again.
    /// </summary>
    private async ValueTask EnsureNoDuplicateAsync(
        Guid collectionId,
        string tenantId,
        string hash,
        Guid? exceptDocumentId,
        CancellationToken cancellationToken)
    {
        var documents = await _catalog.ListDocumentsAsync(collectionId, tenantId, cancellationToken);
        foreach (var other in documents.Where(candidate =>
                     candidate.Id != exceptDocumentId
                     && string.Equals(candidate.ContentHash, hash, StringComparison.Ordinal)))
        {
            if (other.Status == RagDocumentStatus.Failed)
            {
                await DeleteDocumentAsync(other.Id, tenantId, cancellationToken);
                continue;
            }

            throw new RagDuplicateDocumentException(collectionId, hash, other.Id, other.Title, other.Status);
        }
    }

    /// <inheritdoc />
    public async ValueTask<RagDocumentRecord?> UpdateDocumentAsync(
        Guid id,
        string tenantId,
        SaveRagDocumentCommand command,
        ChunkingOptions? chunkingOptions,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        ValidateDocument(command);
        if (chunkingOptions is not null)
        {
            chunkingOptions.Validate();
            _ = _chunkerFactory?.Create(chunkingOptions, tenantId)
                ?? throw new InvalidOperationException(
                    "Chunking options require an IChunkerFactory to be configured.");
        }

        var existing = await _catalog.GetDocumentAsync(
            id,
            tenantId,
            cancellationToken);
        if (existing is null || existing.Status == RagDocumentStatus.Deleting)
        {
            return null;
        }

        var collection = await GetEnabledCollectionAsync(
            existing.CollectionId,
            tenantId,
            cancellationToken);
        await EnsureNoDuplicateAsync(
            existing.CollectionId,
            existing.TenantId,
            RagContentHash.Compute(command.Content),
            exceptDocumentId: existing.Id,
            cancellationToken);

        // Record the new content as Processing before anything is removed: a crash after this write leaves a Processing
        // document that a worker re-runs, never a Ready record whose chunks are gone. The previous attempt's chunks
        // (also those a failed attempt left) are removed afterwards by a delete on the document id.
        var updated = existing with
        {
            Title = command.Title.Trim(),
            Description = command.Description?.Trim() ?? string.Empty,
            Tags = NormalizeTags(command.Tags),
            Importance = Math.Clamp(command.Importance, 1, 5),
            FileName = command.FileName.Trim(),
            ContentType = command.ContentType.Trim(),
            Content = command.Content,
            ContentHash = RagContentHash.Compute(command.Content),
            PageSpans = command.PageSpans,
            IndexingOptions = chunkingOptions ?? existing.IndexingOptions,
            Status = RagDocumentStatus.Processing,
            ChunkIds = [],
            Error = null,
            Warning = null,
            FileSizeBytes = command.FileSizeBytes ?? Encoding.UTF8.GetByteCount(command.Content),
            LineCount = command.LineCount ?? CountLogicalLines(command.Content),
            ClaimedBy = null,
            ClaimExpiresAt = null,
            Attempt = 0,
            NextAttemptAt = null,
            ChunksTotal = 0,
            ChunksDone = 0,
            UpdatedAt = DateTimeOffset.UtcNow,
            // The user who changes the content pays for the re-index; a system update keeps the earlier requester.
            RequestedByUserId = ModelCallUsageScope.CurrentFor(NormalizeTenant(tenantId))?.UserId ?? existing.RequestedByUserId
        };

        // Claimed in the same write (see AddDocumentAsync). A worker or an earlier request that still holds the old claim
        // stops at its next renewal, because the claim holder changed.
        updated = await WithOwnClaimAsync(updated, cancellationToken);
        await _catalog.UpsertDocumentAsync(updated, cancellationToken);
        await DeleteChunksAsync(collection, existing, tenantId, cancellationToken);
        return await _runner.RunAsync(
            collection,
            updated,
            progress: null,
            cancellationToken,
            cleanBeforeAttempt: false);
    }

    /// <summary>
    /// Marks <paramref name="document"/> as claimed by this instance for the synchronous ingestion it is about to run, when
    /// the catalog implements claims. A catalog that does not (the port default throws) keeps the unclaimed behavior.
    /// </summary>
    private async ValueTask<RagDocumentRecord> WithOwnClaimAsync(RagDocumentRecord document, CancellationToken cancellationToken)
    {
        if (!await CatalogSupportsClaimsAsync(document.TenantId, cancellationToken))
        {
            return document;
        }

        return document with
        {
            ClaimedBy = _workerId,
            ClaimExpiresAt = _time.GetUtcNow() + _ingestionOptions.Lease
        };
    }

    private async ValueTask<bool> CatalogSupportsClaimsAsync(string tenantId, CancellationToken cancellationToken)
    {
        if (_catalogSupportsClaims is { } known)
        {
            return known;
        }

        try
        {
            // An unknown id is answered with null by a catalog that supports claims and throws on one that does not.
            _ = await _catalog.TryClaimDocumentAsync(
                Guid.Empty, tenantId, _workerId, _time.GetUtcNow(), _ingestionOptions.Lease, cancellationToken);
            _catalogSupportsClaims = true;
        }
        catch (NotSupportedException)
        {
            _catalogSupportsClaims = false;
            _logger.LogWarning(
                "The RAG catalog {CatalogType} does not support ingestion claims: documents are indexed without a lease and " +
                "the recovery worker cannot resume them after a crash.",
                _catalog.GetType().Name);
        }

        return _catalogSupportsClaims.Value;
    }

    /// <inheritdoc />
    public async ValueTask<RagDocumentRecord?> RetryDocumentAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        var document = await _catalog.GetDocumentAsync(id, tenantId, cancellationToken);
        if (document is null)
        {
            return null;
        }

        if (!await CatalogSupportsClaimsAsync(tenantId, cancellationToken))
        {
            // Nothing could pick a re-queued document up: the worker needs claims.
            throw new NotSupportedException(
                $"{_catalog.GetType().Name} does not support ingestion claims, so a failed document cannot be retried.");
        }

        if (document.Status != RagDocumentStatus.Failed)
        {
            throw new RagDocumentNotRetryableException(id, document.Status);
        }

        var retried = document with
        {
            Status = RagDocumentStatus.Processing,
            Error = null,
            Attempt = 0,
            NextAttemptAt = null,
            ClaimedBy = null,
            ClaimExpiresAt = null,
            ChunksTotal = 0,
            ChunksDone = 0,
            UpdatedAt = _time.GetUtcNow(),
            // The user who retries pays for the new attempts, which run later in the background without a request.
            RequestedByUserId = ModelCallUsageScope.CurrentFor(document.TenantId)?.UserId ?? document.RequestedByUserId
        };
        await _catalog.UpsertDocumentAsync(retried, cancellationToken);
        _ingestionSignal?.Notify();
        return retried;
    }

    /// <inheritdoc />
    public async ValueTask<RagDocumentRecord?> RebuildGraphAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        var document = await _catalog.GetDocumentAsync(id, tenantId, cancellationToken);
        if (document is null)
        {
            return null;
        }

        if (document.Status != RagDocumentStatus.Ready)
        {
            throw new RagGraphRebuildNotPossibleException(
                RagGraphRebuildNotPossibleException.NotReady,
                $"Document {id} is {document.Status}; the graph of a document can be rebuilt only when it is Ready.");
        }

        var collection = await _catalog.GetCollectionAsync(document.CollectionId, tenantId, cancellationToken);
        if (collection is null)
        {
            return null;
        }

        var now = _time.GetUtcNow();
        if (_graphRebuilds.ContainsKey(id) || document.GraphRebuildUntil > now)
        {
            throw new RagGraphRebuildNotPossibleException(
                RagGraphRebuildNotPossibleException.AlreadyRunning,
                $"The knowledge graph of document {id} is already being rebuilt.");
        }

        IGraphDocumentStore graphStore;
        try
        {
            (graphStore, _) = await ResolveGraphStoresAsync(tenantId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "The graph store of tenant {TenantId} could not be resolved for a graph rebuild.", tenantId);
            throw new RagGraphRebuildNotPossibleException(
                RagGraphRebuildNotPossibleException.NoGraphStore,
                "The knowledge graph store of this tenant is not available.");
        }

        if (graphStore is NullGraphDocumentStore || _entityExtractor is null)
        {
            throw new RagGraphRebuildNotPossibleException(
                RagGraphRebuildNotPossibleException.NoGraphStore,
                graphStore is NullGraphDocumentStore
                    ? "This tenant has no knowledge graph store, so there is no graph to rebuild."
                    : "Entity extraction is not enabled, so the knowledge graph cannot be rebuilt.");
        }

        // The user who asks pays for the extraction, which runs later in the background without a request.
        var requestedBy = ModelCallUsageScope.CurrentFor(tenantId)?.UserId;
        var marked = document with { GraphRebuildUntil = now + _ingestionOptions.Lease, UpdatedAt = now };
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_graphRebuilds.TryAdd(id, completion.Task))
        {
            throw new RagGraphRebuildNotPossibleException(
                RagGraphRebuildNotPossibleException.AlreadyRunning,
                $"The knowledge graph of document {id} is already being rebuilt.");
        }

        try
        {
            await _catalog.UpsertDocumentAsync(marked, cancellationToken);
        }
        catch
        {
            _graphRebuilds.TryRemove(id, out _);
            throw;
        }

        // Not tied to the request: the rebuild outlives it and stops only with the service.
        _ = Task.Run(() => RunGraphRebuildAsync(collection, marked, requestedBy, completion), CancellationToken.None);
        return marked;
    }

    /// <summary>Waits for the background graph rebuild of the document, when this instance runs one. For tests.</summary>
    internal Task WaitForGraphRebuildAsync(Guid documentId)
        => _graphRebuilds.TryGetValue(documentId, out var running) ? running : Task.CompletedTask;

    private async Task RunGraphRebuildAsync(
        RagCollectionRecord collection,
        RagDocumentRecord marked,
        string? requestedBy,
        TaskCompletionSource completion)
    {
        try
        {
            using var rebuildCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            var keepAlive = KeepGraphRebuildMarkerAsync(marked, rebuildCts);
            GraphRebuildOutcome outcome;
            try
            {
                outcome = await _runner.RebuildGraphAsync(collection, marked, requestedBy, rebuildCts.Token);
            }
            catch (OperationCanceledException)
            {
                // The service is stopping, or the document changed under the rebuild: leave the record as it is. The marker expires.
                _logger.LogInformation("The graph rebuild of document {DocumentId} was cancelled.", marked.Id);
                return;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "The graph rebuild of document {DocumentId} in tenant {TenantId} failed unexpectedly.", marked.Id, marked.TenantId);
                outcome = new GraphRebuildOutcome(GraphRebuildStatus.Failed, "Unexpected error.");
            }
            finally
            {
                rebuildCts.Cancel();
                await keepAlive.ConfigureAwait(false);
            }

            await FinishGraphRebuildAsync(marked, outcome);
        }
        finally
        {
            _graphRebuilds.TryRemove(marked.Id, out _);
            completion.TrySetResult();
        }
    }

    /// <summary>
    /// Keeps the rebuild marker alive at a third of the lease while the rebuild runs (entity extraction can take minutes), and cancels the
    /// rebuild when the document was deleted, left <c>Ready</c> or was indexed again meanwhile. Ends when <paramref name="rebuild"/> is cancelled.
    /// </summary>
    private async Task KeepGraphRebuildMarkerAsync(RagDocumentRecord marked, CancellationTokenSource rebuild)
    {
        var interval = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond * 10, _ingestionOptions.Lease.Ticks / 3));
        using var timer = new PeriodicTimer(interval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(rebuild.Token).ConfigureAwait(false))
            {
                var fresh = await _catalog.GetDocumentAsync(marked.Id, marked.TenantId, CancellationToken.None);
                if (fresh is null || fresh.Status != RagDocumentStatus.Ready || !fresh.ChunkIds.SequenceEqual(marked.ChunkIds))
                {
                    rebuild.Cancel();
                    return;
                }

                var now = _time.GetUtcNow();
                await _catalog.UpsertDocumentAsync(
                    fresh with { GraphRebuildUntil = now + _ingestionOptions.Lease, UpdatedAt = now },
                    CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
            // The rebuild ended.
        }
        catch (Exception exception)
        {
            // A store hiccup must not stop the rebuild; the marker may expire and a second rebuild can be requested.
            _logger.LogWarning(exception, "The graph rebuild marker of document {DocumentId} could not be renewed.", marked.Id);
        }
    }

    /// <summary>
    /// Records the outcome on the current record of the document (not on the snapshot the rebuild started from, so an edit made
    /// meanwhile is not overwritten): the warning is cleared on success and set again on failure, and the marker is removed. A document
    /// that was deleted meanwhile loses the graph the rebuild wrote; one that was indexed again keeps the graph its own ingestion wrote.
    /// </summary>
    private async Task FinishGraphRebuildAsync(RagDocumentRecord marked, GraphRebuildOutcome outcome)
    {
        try
        {
            var fresh = await _catalog.GetDocumentAsync(marked.Id, marked.TenantId, CancellationToken.None);
            if (fresh is null)
            {
                if (outcome.Status == GraphRebuildStatus.Rebuilt)
                {
                    await DeleteGraphDocumentAsync(marked.TenantId, marked.Id, CancellationToken.None);
                }

                return;
            }

            if (fresh.Status != RagDocumentStatus.Ready || !fresh.ChunkIds.SequenceEqual(marked.ChunkIds))
            {
                _logger.LogInformation(
                    "The graph rebuild result of document {DocumentId} was discarded: the document was indexed again meanwhile.",
                    marked.Id);
                return;
            }

            var warning = outcome.Status switch
            {
                GraphRebuildStatus.Rebuilt => null,
                GraphRebuildStatus.Failed => RagIngestionRunner.GraphIncompleteWarning,
                _ => fresh.Warning
            };
            await _catalog.UpsertDocumentAsync(
                fresh with { Warning = warning, GraphRebuildUntil = null, UpdatedAt = _time.GetUtcNow() },
                CancellationToken.None);

            if (outcome.Status == GraphRebuildStatus.Rebuilt)
            {
                _logger.LogInformation("The knowledge graph of document {DocumentId} in tenant {TenantId} was rebuilt.", marked.Id, marked.TenantId);
            }
            else
            {
                _logger.LogWarning(
                    "The graph rebuild of document {DocumentId} in tenant {TenantId} did not complete ({Status}: {Reason}); the document keeps its warning.",
                    marked.Id,
                    marked.TenantId,
                    outcome.Status,
                    outcome.Reason);
            }
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "The outcome of the graph rebuild of document {DocumentId} could not be recorded.", marked.Id);
        }
    }

    /// <inheritdoc />
    public async ValueTask<int> RecoverIngestionAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        }
        catch (ModuleNotEnabledException)
        {
            // The tenant has no enabled vector storage module: nothing can be indexed for it, and the pass moves on.
            _logger.LogDebug("Skipping ingestion recovery for tenant {TenantId}: vector storage is not enabled.", tenantId);
            return 0;
        }

        var candidates = await _catalog.ListDocumentsByStatusAsync(
            tenantId,
            RagDocumentStatus.Processing,
            RecoveryBatchSize,
            cancellationToken);
        var retry = new IngestionRetryPolicy(_ingestionOptions.MaxAttempts, _ingestionOptions.BackoffFor);
        var recovered = 0;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = _time.GetUtcNow();
            if (candidate.ClaimExpiresAt > now || candidate.NextAttemptAt > now)
            {
                // A live claim or a back-off: not due yet; the atomic claim below would refuse it as well.
                continue;
            }

            try
            {
                if (await RecoverDocumentAsync(candidate, retry, cancellationToken))
                {
                    recovered++;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // The runner has recorded the outcome (retry or Failed) and logged it; one document never stops the pass.
                _logger.LogDebug(
                    exception,
                    "Recovery of document {DocumentId} of tenant {TenantId} ended with an error.",
                    candidate.Id,
                    tenantId);
            }
        }

        return recovered;
    }

    /// <summary>Documents a recovery pass looks at per tenant.</summary>
    internal const int RecoveryBatchSize = 50;

    private async Task<bool> RecoverDocumentAsync(
        RagDocumentRecord candidate,
        IngestionRetryPolicy retry,
        CancellationToken cancellationToken)
    {
        RagDocumentRecord? claimed;
        try
        {
            claimed = await _catalog.TryClaimDocumentAsync(
                candidate.Id,
                candidate.TenantId,
                _workerId,
                _time.GetUtcNow(),
                _ingestionOptions.Lease,
                cancellationToken);
        }
        catch (ModuleNotEnabledException)
        {
            // The module-gated catalog refuses claims (and every write) of a tenant whose vector storage module is off, so
            // no state can be recorded: the document waits Processing until the module is enabled again.
            _logger.LogDebug(
                "Skipping document {DocumentId} of tenant {TenantId}: vector storage is not enabled for the tenant.",
                candidate.Id,
                candidate.TenantId);
            return false;
        }

        if (claimed is null)
        {
            return false;
        }

        _logger.LogInformation(
            "Recovering ingestion of document {DocumentId} of tenant {TenantId} (attempt {Attempt}, previous claim by {PreviousClaim}).",
            claimed.Id,
            claimed.TenantId,
            claimed.Attempt + 1,
            candidate.ClaimedBy ?? "nobody");

        var collection = await _catalog.GetCollectionAsync(claimed.CollectionId, claimed.TenantId, cancellationToken);
        if (collection is null)
        {
            await FailUnclaimedAsync(claimed, "The collection of the document no longer exists.");
            return false;
        }

        try
        {
            await GuardEmbeddingModuleEnabledAsync(claimed.TenantId, collection.EmbeddingModuleName, cancellationToken);
            await _runner.RunAsync(
                collection,
                claimed,
                progress: null,
                cancellationToken,
                cleanBeforeAttempt: true,
                retry);
        }
        catch (ModuleNotEnabledException exception)
        {
            // Raised by the guard above, or by the runner after it recorded Failed itself (then nothing is left to
            // change): the embedding module is off, which retrying cannot fix.
            await FailUnclaimedAsync(claimed, exception.Message);
            return false;
        }
        catch (IngestionClaimLostException)
        {
            _logger.LogInformation(
                "Recovery of document {DocumentId} of tenant {TenantId} stopped: the claim was lost.",
                claimed.Id,
                claimed.TenantId);
            return false;
        }

        LariDiagnostics.RagIngestRecoveredCounter.Add(1);
        _logger.LogInformation(
            "Recovered ingestion of document {DocumentId} of tenant {TenantId}.", claimed.Id, claimed.TenantId);
        return true;
    }

    /// <summary>Ends a still-Processing document Failed without running it, unless it changed meanwhile.</summary>
    private async Task FailUnclaimedAsync(RagDocumentRecord document, string error)
    {
        try
        {
            var current = await _catalog.GetDocumentAsync(document.Id, document.TenantId, CancellationToken.None);
            if (current is null || current.Status != RagDocumentStatus.Processing)
            {
                return;
            }

            await _catalog.UpsertDocumentAsync(
                current with
                {
                    Status = RagDocumentStatus.Failed,
                    Error = error,
                    ClaimedBy = null,
                    ClaimExpiresAt = null,
                    NextAttemptAt = null,
                    UpdatedAt = _time.GetUtcNow()
                },
                CancellationToken.None);
            LariDiagnostics.RagIngestFailedPermanentCounter.Add(1);
            _logger.LogError(
                "Ingestion of document {DocumentId} in tenant {TenantId} failed permanently: {Error}",
                document.Id,
                document.TenantId,
                error);
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Failed to record the Failed state of document {DocumentId}; it is retried on the next pass.",
                document.Id);
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> DeleteDocumentAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        var document = await _catalog.GetDocumentAsync(
            id,
            tenantId,
            cancellationToken);
        if (document is null)
        {
            return false;
        }

        var collection = await _catalog.GetCollectionAsync(
            document.CollectionId,
            tenantId,
            cancellationToken);

        // Two-phase delete: the record is first marked Deleting, then the chunks are removed from every backend, and only
        // then is the catalog record deleted. A failure in the chunk cleanup leaves the Deleting record behind, which
        // remembers that chunks may survive and lets a retry (or the reconciler) finish the job; a Deleting document is
        // invisible to document search and update.
        if (document.Status != RagDocumentStatus.Deleting)
        {
            await _catalog.UpsertDocumentAsync(
                document with { Status = RagDocumentStatus.Deleting, UpdatedAt = DateTimeOffset.UtcNow },
                cancellationToken);
        }

        if (collection is not null)
        {
            try
            {
                if (!await DeleteChunksAsync(collection, document, tenantId, cancellationToken))
                {
                    throw new InvalidOperationException("The document could not be removed from the graph store.");
                }
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "Failed to delete one or more chunks for document {DocumentId}; the record stays in the Deleting state " +
                    "and the delete is retried.",
                    document.Id);
                return true;
            }
        }

        var catalogDeleted = await _catalog.DeleteDocumentAsync(
            id,
            tenantId,
            cancellationToken);
        if (!catalogDeleted)
        {
            return false;
        }

        return true;
    }

    /// <inheritdoc />
    public async ValueTask<int> ReconcileDeletionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        var completed = 0;
        foreach (var collection in await _catalog.ListCollectionsAsync(tenantId, cancellationToken))
        {
            var documents = await _catalog.ListDocumentsAsync(collection.Id, tenantId, cancellationToken);
            foreach (var document in documents.Where(candidate => candidate.Status == RagDocumentStatus.Deleting))
            {
                try
                {
                    await DeleteDocumentAsync(document.Id, tenantId, cancellationToken);
                    if (await _catalog.GetDocumentAsync(document.Id, tenantId, cancellationToken) is null)
                    {
                        completed++;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        exception,
                        "Reconciliation could not finish deleting document {DocumentId} of tenant {TenantId}; it is retried on the next pass.",
                        document.Id,
                        tenantId);
                }
            }
        }

        return completed + await ReconcileCleanupAsync(tenantId, cancellationToken);
    }

    /// <summary>
    /// Drains the tenant's durable cleanup tasks: up to <see cref="CleanupBatchSize"/> per pass, oldest first. A task
    /// that failed <see cref="MaxCleanupAttempts"/> times is logged at error level and kept for an operator.
    /// Returns the number of tasks completed.
    /// </summary>
    private async ValueTask<int> ReconcileCleanupAsync(string tenantId, CancellationToken cancellationToken)
    {
        if (_cleanupStore is null)
        {
            return 0;
        }

        var normalizedTenant = NormalizeTenant(tenantId);
        var tasks = await _cleanupStore.ListAsync(normalizedTenant, CleanupBatchSize, cancellationToken);
        if (tasks.Count == 0)
        {
            return 0;
        }

        _logger.LogInformation(
            "{Count} pending RAG cleanup tasks for tenant {TenantId}.",
            tasks.Count,
            normalizedTenant);

        var completed = 0;
        foreach (var task in tasks)
        {
            if (task.Attempts >= MaxCleanupAttempts)
            {
                _logger.LogError(
                    "RAG cleanup task {TaskId} ({Kind}, collection {CollectionId}) of tenant {TenantId} failed {Attempts} times " +
                    "and is no longer retried; it is kept for an operator. Last error: {LastError}",
                    task.Id,
                    task.Kind,
                    task.CollectionId,
                    task.TenantId,
                    task.Attempts,
                    task.LastError);
                continue;
            }

            try
            {
                var (done, error) = task.Kind == RagCleanupTaskKind.CollectionDelete
                    ? (true, await RunCollectionCleanupAsync(task, cancellationToken))
                    : await RunProvisionCleanupAsync(task, cancellationToken);
                if (error is not null)
                {
                    await _cleanupStore.RecordFailureAsync(task.Id, task.TenantId, error, cancellationToken);
                    if (task.Attempts + 1 >= MaxCleanupAttempts)
                    {
                        _logger.LogError(
                            "RAG cleanup task {TaskId} of tenant {TenantId} failed {Attempts} times and is abandoned; " +
                            "it is kept for an operator. Last error: {LastError}",
                            task.Id,
                            task.TenantId,
                            task.Attempts + 1,
                            error);
                    }
                }
                else if (done && await _cleanupStore.CompleteAsync(task.Id, task.TenantId, cancellationToken))
                {
                    completed++;
                }
            }
            catch (Exception exception) when (IsCleanupFailure(exception, cancellationToken))
            {
                _logger.LogWarning(
                    exception,
                    "Reconciliation could not process cleanup task {TaskId} of tenant {TenantId}; it is retried on the next pass.",
                    task.Id,
                    task.TenantId);
            }
        }

        return completed;
    }

    /// <summary>
    /// A provision task means "a vector collection may exist for this id": it is removed unless the catalog has a row
    /// with the collection id (the create finished). Returns (done, error); (false, null) defers a task that may
    /// still belong to a running create.
    /// </summary>
    private async ValueTask<(bool Done, string? Error)> RunProvisionCleanupAsync(
        RagCleanupTask task,
        CancellationToken cancellationToken)
    {
        if (await _catalog.GetCollectionAsync(task.CollectionId, task.TenantId, cancellationToken) is not null)
        {
            return (true, null);
        }

        if (task.Attempts == 0 && DateTimeOffset.UtcNow - task.CreatedAt < ProvisionGracePeriod)
        {
            return (false, null);
        }

        try
        {
            var vectorStore = await ResolveVectorStoreAsync(task.TenantId, cancellationToken);
            await vectorStore.DeleteCollectionAsync(task.VectorStoreName, cancellationToken);
            return (true, null);
        }
        catch (Exception exception) when (IsCleanupFailure(exception, cancellationToken))
        {
            _logger.LogWarning(
                exception,
                "Failed to delete the orphan vector-store collection {VectorStoreName}; it is retried on the next pass.",
                task.VectorStoreName);
            return (false, TruncateError($"vector collection '{task.VectorStoreName}': {exception.Message}"));
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<RagQueryResult>> SearchAsync(
        Guid collectionId,
        string tenantId,
        string query,
        int limit = 5,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Provide the search text.", nameof(query));
        }

        var collection = await GetEnabledCollectionAsync(
            collectionId,
            tenantId,
            cancellationToken);
        var effectiveConfig = await ResolveEffectiveConfigAsync(collection, tenantId, null, cancellationToken);
        var results = await PerformHybridSearchAsync(
            collection,
            tenantId,
            query.Trim(),
            limit,
            effectiveConfig,
            cancellationToken);
        await RecordQueryLogAsync(collection, tenantId, query.Trim(), results, effectiveConfig, cancellationToken);
        return results;
    }

    /// <summary>
    /// Resolves the search configuration once per search: agent-bound policy, then collection configuration, then module
    /// default. Without a resolver the collection configuration (or the built-in default) applies.
    /// </summary>
    private async ValueTask<EffectiveRagSearchConfig> ResolveEffectiveConfigAsync(
        RagCollectionRecord collection,
        string tenantId,
        AgentId? agentId,
        CancellationToken cancellationToken)
        => _configResolver is not null
            ? await _configResolver.ResolveAsync(collection.Id, tenantId, agentId, cancellationToken)
            : new EffectiveRagSearchConfig(collection.HybridConfig ?? HybridSearchConfig.CreateDefault(), collection.QueryLogEnabled);

    /// <summary>
    /// Runs one collection search and records <c>lari.rag.query.duration</c> and <c>lari.rag.query.results</c> with the retrieval mode that
    /// ran. A search that ends in an exception records nothing (the failure is in the trace and the log); a search with no usable source
    /// returns at once and is not counted as a query.
    /// </summary>
    private async ValueTask<IReadOnlyList<RagQueryResult>> PerformHybridSearchAsync(
        RagCollectionRecord collection,
        string tenantId,
        string query,
        int limit,
        EffectiveRagSearchConfig effectiveConfig,
        CancellationToken cancellationToken,
        string? documentIdFilter = null)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var mode = new System.Runtime.CompilerServices.StrongBox<string?>(null);
        var results = await PerformHybridSearchCoreAsync(
            collection, tenantId, query, limit, effectiveConfig, mode, cancellationToken, documentIdFilter);
        if (mode.Value is { } ran)
        {
            LariDiagnostics.RecordRagQuery(ran, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds, results.Count);
        }

        return results;
    }

    /// <summary>
    /// The retrieval mode of a search from the sources that returned candidates: one source is named after itself (<c>vector</c>,
    /// <c>text</c> for the keyword source, <c>graph</c>); vector with keyword is <c>hybrid</c>; any combination with the graph source
    /// is <c>fusion</c> (graph and vector candidates fused).
    /// </summary>
    internal static string RagModeOf(IEnumerable<string> sources)
    {
        var set = sources.ToHashSet(StringComparer.Ordinal);
        return set.Count > 1
            ? set.Contains("graph") ? LariDiagnostics.RagModeFusion : LariDiagnostics.RagModeHybrid
            : set.Contains("keyword") ? LariDiagnostics.RagModeText
            : set.Contains("graph") ? LariDiagnostics.RagModeGraph
            : LariDiagnostics.RagModeVector;
    }

    private async ValueTask<IReadOnlyList<RagQueryResult>> PerformHybridSearchCoreAsync(
        RagCollectionRecord collection,
        string tenantId,
        string query,
        int limit,
        EffectiveRagSearchConfig effectiveConfig,
        System.Runtime.CompilerServices.StrongBox<string?> mode,
        CancellationToken cancellationToken,
        string? documentIdFilter = null)
    {
        // Query expansion, entity extraction and reranking below are model calls the retrieval ports cannot attribute on
        // their own; the scope lets the usage recorder bill them to this tenant and collection.
        using var usageScope = ModelCallUsageScope.Begin(new ModelCallAttribution(
            tenantId, ModuleName: "rag", Collection: collection.Name));
        var clampedLimit = Math.Clamp(limit, 1, RagSearchLimits.MaxResultsCeiling);

        var hybridConfig = effectiveConfig.HybridSearch;
        // A stored MaxResults below 1 (a record older than the save validation) still returns one result, like every other path.
        clampedLimit = Math.Min(clampedLimit, Math.Max(1, hybridConfig.MaxResults));

        // Phase 6.2: resolve the tenant's graph store/retrieval backend once,
        // used for both the vector-only enrichment path and the hybrid graph
        // strategy below (falls back to the startup singletons without a resolver).
        var (graphStore, graphBackend) = await ResolveGraphStoresAsync(tenantId, cancellationToken);

        // G15: Expand query using HyDE if enabled
        var expandedQueries = new List<string> { query };
        // HyDE only feeds the vector source, so a disabled vector source never pays for it.
        if (hybridConfig.VectorEnabled && hybridConfig.HyDEEnabled && _queryExpander is not null)
        {
            try
            {
                var hydeAnswers = await _queryExpander.ExpandAsync(
                    query,
                    Math.Clamp(hybridConfig.HyDECount, 1, 5),
                    cancellationToken);
                // The expander may echo the original query; it is searched once.
                expandedQueries.AddRange(hydeAnswers
                    .Where(answer => !string.IsNullOrWhiteSpace(answer) && !string.Equals(answer, query, StringComparison.Ordinal))
                    .Distinct(StringComparer.Ordinal)
                    .Take(Math.Clamp(hybridConfig.HyDECount, 1, 5)));
                _logger.LogDebug(
                    "HyDE expanded query '{OriginalQuery}' into {Count} queries",
                    query,
                    expandedQueries.Count);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "HyDE query expansion failed for query '{Query}'; falling back to original query",
                    query);
            }
        }

        // If no hybrid backends are configured or available, fall back to vector-only search
        if (_hybridComponentFactory is null 
            || (_keywordBackend is null && graphBackend is null)
            || (!hybridConfig.KeywordEnabled && !hybridConfig.GraphEnabled))
        {
            // A disabled vector source is never queried, so without any usable source the search is empty.
            if (!hybridConfig.VectorEnabled)
            {
                if (_noUsableSourceWarned.TryAdd(collection.Id, 0))
                {
                    _logger.LogWarning(
                        "Search on collection {CollectionId} returns no results: no enabled search source is usable " +
                        "(the vector source is disabled and no enabled keyword or graph backend is available).",
                        collection.Id);
                }

                return [];
            }

            var (_, rag) = await ResolveStoreAsync(tenantId, collection.EmbeddingModuleName, collection, cancellationToken);
            var vectorResults = await SearchVectorAsync(
                rag,
                collection,
                expandedQueries,
                documentIdFilter,
                clampedLimit,
                cancellationToken);

            // Enrich vector results with graph scores when graph is enabled
            if (hybridConfig.GraphEnabled
                && hybridConfig.FusionType != FusionStrategyKind.GraphVector
                && _entityExtractor is not null
                && graphStore is not NullGraphDocumentStore)
            {
                vectorResults = await EnrichWithGraphScoresAsync(
                    graphStore,
                    tenantId,
                    query,
                    vectorResults,
                    TimeSpan.FromMilliseconds(Math.Clamp(hybridConfig.GraphTimeoutMilliseconds, 50, 30_000)),
                    cancellationToken);
            }

            mode.Value = LariDiagnostics.RagModeVector;
            return ApplyScoreFloor(vectorResults, hybridConfig);
        }

        // Perform hybrid search across enabled backends
        var resultsByStrategy = new Dictionary<string, IReadOnlyList<RankedResult>>();

        if (hybridConfig.VectorEnabled)
        {
            var (_, rag) = await ResolveStoreAsync(tenantId, collection.EmbeddingModuleName, collection, cancellationToken);
            var vectorResults = await SearchVectorAsync(
                rag,
                collection,
                expandedQueries,
                documentIdFilter,
                clampedLimit,
                cancellationToken);

            // Enrich vector results with graph scores when graph is enabled
            if (hybridConfig.GraphEnabled
                && hybridConfig.FusionType != FusionStrategyKind.GraphVector
                && _entityExtractor is not null
                && graphStore is not NullGraphDocumentStore)
            {
                vectorResults = await EnrichWithGraphScoresAsync(
                    graphStore,
                    tenantId,
                    query,
                    vectorResults,
                    TimeSpan.FromMilliseconds(Math.Clamp(hybridConfig.GraphTimeoutMilliseconds, 50, 30_000)),
                    cancellationToken);
            }

            resultsByStrategy["vector"] = vectorResults
                .Select(r =>
                {
                    var docId = r.Metadata.TryGetValue(RagMetadataKeys.DocumentId, out var d) ? d.ToString() : "unknown";
                    var chunkIndex = r.Metadata.TryGetValue(RagMetadataKeys.ChunkIndex, out var c) ? c.ToString() : "0";
                    var id = $"{docId}-{chunkIndex}";
                    return new RankedResult(id, r.Content, r.Score, "vector", r.Metadata);
                })
                .ToList();
        }

        if (hybridConfig.KeywordEnabled && _keywordBackend is not null && !KeywordBackendUsable)
        {
            // A collection saved before the keyword backend was known to be process-local: its index is lost on restart
            // and not shared between replicas, so the source is skipped (once per collection per process in the log).
            if (_processLocalKeywordWarned.TryAdd(collection.Id, 0))
            {
                _logger.LogWarning(
                    "Keyword search is enabled on collection {CollectionId} but the registered keyword backend is process-local; " +
                    "the keyword source is skipped. Register a durable keyword backend, or opt in for a single-process host.",
                    collection.Id);
            }
        }
        else if (hybridConfig.KeywordEnabled && _keywordBackend is not null)
        {
            // Keyword retrieval is a best-effort stage: a failure is logged and the search continues without it.
            try
            {
                var keywordResults = await _keywordBackend.SearchAsync(
                    collection.VectorStoreName,
                    query,
                    clampedLimit,
                    documentIdFilter,
                    cancellationToken);
                if (documentIdFilter is not null)
                {
                    keywordResults = keywordResults
                        .Where(r => r.Metadata?.TryGetValue(RagMetadataKeys.DocumentId, out var docId) == true
                            && docId?.ToString() == documentIdFilter)
                        .ToList();
                }
                // Fusion keys on the id, so the keyword candidates use the same chunk id as the vector candidates: <documentId>-<chunkIndex>.
                resultsByStrategy["keyword"] = keywordResults
                    .Select(result => result.Metadata is not null && BuildGraphChunkId(result.Metadata) is { } key
                        ? result with { Id = key }
                        : result)
                    .ToList();
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    exception,
                    "Keyword retrieval failed for collection {CollectionId}; continuing without it.",
                    collection.Id);
            }
        }

        if (hybridConfig.GraphEnabled && graphBackend is not null)
        {
            // Graph candidates come under the latency budget and fall back to vector-only, whatever the fusion type.
            // Under a document filter the graph port cannot narrow by document, so more candidates are requested and the
            // result is trimmed back after filtering.
            var graphWanted = hybridConfig.FusionType == FusionStrategyKind.GraphVector
                ? Math.Min(clampedLimit * 2, 40)
                : clampedLimit;
            var graphCandidates = await GraphCandidateSource.SearchAsync(
                graphBackend,
                tenantId,
                query,
                documentIdFilter is null ? graphWanted : Math.Min(clampedLimit * 10, 200),
                TimeSpan.FromMilliseconds(Math.Clamp(hybridConfig.GraphTimeoutMilliseconds, 50, 30_000)),
                documentIdFilter,
                collection.Id,
                _logger,
                cancellationToken);
            resultsByStrategy["graph"] = documentIdFilter is null
                ? graphCandidates
                : graphCandidates.Take(graphWanted).ToList();
        }

        mode.Value = RagModeOf(resultsByStrategy.Keys);

        // Fuse and rerank results
        var hybridService = await HybridRetrievalService.FromConfigAsync(
            hybridConfig, _hybridComponentFactory, tenantId, _logger, cancellationToken);
        var fusedResults = await hybridService.RetrieveAsync(query, resultsByStrategy, clampedLimit, cancellationToken);

        // Convert back to RagQueryResult
        return ApplyScoreFloor(
            fusedResults
                .Select(r => new RagQueryResult(
                    r.Content,
                    r.Score,
                    r.Metadata ?? new Dictionary<string, object>()))
                .ToList(),
            hybridConfig);
    }

    /// <summary>
    /// The optional relevance floor (<see cref="HybridSearchConfig.MinScore"/>): results below it are dropped, in their order,
    /// before the tools format them. Without a floor the list is returned as it is.
    /// </summary>
    private static IReadOnlyList<RagQueryResult> ApplyScoreFloor(
        IReadOnlyList<RagQueryResult> results,
        HybridSearchConfig config)
        => config.MinScore is { } floor && double.IsFinite(floor)
            ? results.Where(result => result.Score >= floor).ToList()
            : results;

    /// <summary>
    /// Runs the vector search once per query (the original and each HyDE answer), merges the results by chunk
    /// identity and keeps the best score per chunk.
    /// </summary>
    private async Task<IReadOnlyList<RagQueryResult>> SearchVectorAsync(
        IRagService rag,
        RagCollectionRecord collection,
        IReadOnlyList<string> queries,
        string? documentIdFilter,
        int limit,
        CancellationToken cancellationToken)
    {
        var best = new Dictionary<string, RagQueryResult>(StringComparer.Ordinal);
        var unkeyed = new List<RagQueryResult>();
        foreach (var searchQuery in queries)
        {
            var found = documentIdFilter is not null
                ? await rag.SearchAsync(
                    collection.VectorStoreName,
                    searchQuery,
                    new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = documentIdFilter },
                    limit,
                    cancellationToken)
                : await rag.SearchAsync(collection.VectorStoreName, searchQuery, limit, cancellationToken);
            if (queries.Count == 1)
            {
                return found;
            }

            foreach (var result in found)
            {
                var key = BuildGraphChunkId(result.Metadata);
                if (key is null)
                {
                    unkeyed.Add(result);
                }
                else if (!best.TryGetValue(key, out var existing) || result.Score > existing.Score)
                {
                    best[key] = result;
                }
            }
        }

        return best.Values.Concat(unkeyed)
            .OrderByDescending(result => result.Score)
            .Take(limit)
            .ToList();
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<RagQueryResult>> SearchCollectionAsync(
        string collectionName,
        string tenantId,
        string query,
        int limit = 5,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        if (string.IsNullOrWhiteSpace(collectionName))
        {
            throw new ArgumentException(
                "Provide the search collection.",
                nameof(collectionName));
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Provide the search text.", nameof(query));
        }

        var collection = (await _catalog.ListCollectionsAsync(
                tenantId,
                cancellationToken))
            .FirstOrDefault(candidate =>
                candidate.IsEnabled
                && (candidate.VectorStoreName.Equals(
                        collectionName.Trim(),
                        StringComparison.OrdinalIgnoreCase)
                    || candidate.Name.Equals(
                        collectionName.Trim(),
                        StringComparison.OrdinalIgnoreCase)))
            ?? throw new KeyNotFoundException(
                "Collection not found for this tenant.");
        var effectiveConfig = await ResolveEffectiveConfigAsync(collection, tenantId, agentId, cancellationToken);
        var results = await PerformHybridSearchAsync(
            collection,
            tenantId,
            query.Trim(),
            limit,
            effectiveConfig,
            cancellationToken);
        await RecordQueryLogAsync(collection, tenantId, query.Trim(), results, effectiveConfig, cancellationToken);
        return results;
    }

    /// <inheritdoc />
    public async ValueTask<(
        RagDocumentRecord Document,
        IReadOnlyList<RagQueryResult> Results)> SearchDocumentAsync(
        Guid documentId,
        string tenantId,
        string query,
        int limit = 5,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
    {
        await GuardVectorStorageEnabledAsync(tenantId, cancellationToken);
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new ArgumentException("Provide the search subject.", nameof(query));
        }

        var document = await _catalog.GetDocumentAsync(
            documentId,
            tenantId,
            cancellationToken)
            ?? throw new KeyNotFoundException(
                "Document not found for this tenant.");
        if (document.Status != RagDocumentStatus.Ready)
        {
            throw new InvalidOperationException(
                "The document is not yet ready for search.");
        }

        var collection = await GetEnabledCollectionAsync(
            document.CollectionId,
            tenantId,
            cancellationToken);
        var effectiveConfig = await ResolveEffectiveConfigAsync(collection, tenantId, agentId, cancellationToken);
        var results = await PerformHybridSearchAsync(
            collection,
            tenantId,
            query.Trim(),
            limit,
            effectiveConfig,
            cancellationToken,
            documentIdFilter: document.Id.ToString());
        await RecordQueryLogAsync(collection, tenantId, query.Trim(), results, effectiveConfig, cancellationToken);
        return (document, results);
    }

    private async Task RecordQueryLogAsync(
        RagCollectionRecord collection,
        string tenantId,
        string query,
        IReadOnlyList<RagQueryResult> results,
        EffectiveRagSearchConfig effectiveConfig,
        CancellationToken cancellationToken)
    {
        if (!effectiveConfig.QueryLogEnabled)
        {
            return;
        }

        try
        {
            var logResults = new QueryLogResult[results.Count];
            for (var position = 0; position < results.Count; position++)
            {
                var result = results[position];
                logResults[position] = new QueryLogResult(
                    BuildGraphChunkId(result.Metadata),
                    position,
                    result.Score);
            }

            await _queryLogStore.RecordSearchAsync(
                new QueryLogEntry(
                    Guid.CreateVersion7(),
                    NormalizeTenant(tenantId),
                    query,
                    DateTimeOffset.UtcNow,
                    logResults),
                cancellationToken);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Failed to record the query log for query '{Query}' in tenant {TenantId}; the search itself succeeded.",
                query,
                tenantId);
        }
    }

    private static string? BuildGraphChunkId(IDictionary<string, object> metadata)
    {
        if (!metadata.TryGetValue(RagMetadataKeys.DocumentId, out var documentId)
            || documentId is null
            || !metadata.TryGetValue(RagMetadataKeys.ChunkIndex, out var chunkIndex)
            || chunkIndex is null)
        {
            return null;
        }

        return $"{documentId}-{chunkIndex}";
    }

    private async ValueTask<RagCollectionRecord> GetEnabledCollectionAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var collection = await _catalog.GetCollectionAsync(
            id,
            tenantId,
            cancellationToken)
            ?? throw new KeyNotFoundException("Collection not found.");
        if (!collection.IsEnabled)
        {
            throw new InvalidOperationException("The collection is disabled.");
        }

        return collection;
    }

    private async Task<bool> DeleteChunksAsync(
        RagCollectionRecord collection,
        RagDocumentRecord document,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var vectorStore = await ResolveVectorStoreAsync(tenantId, cancellationToken);
        // One filtered delete removes every chunk of the document, also those a failed indexing never recorded.
        await vectorStore.DeleteByFilterAsync(
            collection.VectorStoreName,
            new Dictionary<string, object> { [RagMetadataKeys.DocumentId] = document.Id.ToString() },
            cancellationToken);

        if (_keywordBackend is not null)
        {
            foreach (var chunkId in document.ChunkIds)
            {
                await _keywordBackend.DeleteAsync(
                    collection.VectorStoreName,
                    chunkId,
                    cancellationToken);
            }
        }

        return await DeleteGraphDocumentAsync(document, cancellationToken);
    }

    private Task<bool> DeleteGraphDocumentAsync(
        RagDocumentRecord document,
        CancellationToken cancellationToken)
        => DeleteGraphDocumentAsync(document.TenantId, document.Id, cancellationToken);

    private async Task<bool> DeleteGraphDocumentAsync(
        string tenantId,
        Guid documentId,
        CancellationToken cancellationToken)
    {
        try
        {
            var (graphStore, _) = await ResolveGraphStoresAsync(tenantId, cancellationToken);
            await graphStore.DeleteDocumentAsync(
                tenantId,
                documentId,
                cancellationToken);
            return true;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Failed to delete document {DocumentId} from the document graph; vector chunks were removed.",
                documentId);
            return false;
        }
    }

    /// <summary>Whether keyword search may use the registered backend: a process-local index is refused unless the host opted in.</summary>
    private bool KeywordBackendUsable => _keywordBackend is not null && (_keywordBackend.IsDurable || _allowProcessLocalKeywordIndex);

    private void GuardKeywordBackendDurable(HybridSearchConfig? config)
    {
        if (config?.KeywordEnabled == true && _keywordBackend is { IsDurable: false } && !_allowProcessLocalKeywordIndex)
        {
            throw new ArgumentException(
                "Keyword search needs a durable keyword backend; the registered one is process-local.");
        }
    }

    private void ValidateCollection(SaveRagCollectionCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Name))
        {
            throw new ArgumentException("Provide the collection name.");
        }

        if (command.Name.Trim().Length > 120)
        {
            throw new ArgumentException(
                "The collection name must be at most 120 characters.");
        }

        if (command.EmbeddingDimensions is < 1 or > 65536)
        {
            throw new ArgumentException("The embedding dimension is invalid.");
        }

        ValidateHybridSearch(command.HybridSearch);
    }

    private void ValidateHybridSearch(HybridSearchConfig? config)
    {
        if (config is null)
        {
            return;
        }

        if (HybridSearchConfigValidation.Validate(config) is { } configError)
        {
            throw new ArgumentException(configError);
        }

        if (RerankModelValidation.Validate(config, _chatClientProvider) is { } rerankError)
        {
            throw new ArgumentException(rerankError);
        }
    }

    private static void ValidateDocument(SaveRagDocumentCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Title))
        {
            throw new ArgumentException("Provide the document title.");
        }

        if (string.IsNullOrWhiteSpace(command.Content))
        {
            throw new ArgumentException("The document has no content.");
        }

        if (command.Importance is < 1 or > 5)
        {
            throw new ArgumentException("Importance must be between 1 and 5.");
        }
    }

    private static IReadOnlyList<string> NormalizeTags(
        IReadOnlyList<string>? tags)
        => (tags ?? [])
            .Select(tag => tag.Trim())
            .Where(tag => tag.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray();

    private static string BuildVectorStoreName(
        string tenantId,
        string name,
        Guid id)
    {
        var source = $"{NormalizeTenant(tenantId)}-{name}".ToLowerInvariant();
        var slug = new StringBuilder(source.Length);
        foreach (var character in source)
        {
            slug.Append(char.IsLetterOrDigit(character) ? character : '-');
        }

        var normalized = string.Join(
            '-',
            slug.ToString().Split(
                '-',
                StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length > 42)
        {
            normalized = normalized[..42].TrimEnd('-');
        }

        return $"lari-{normalized}-{id:N}"[..Math.Min(
            63,
            $"lari-{normalized}-{id:N}".Length)];
    }

    private static string NormalizeTenant(string tenantId)
        => string.IsNullOrWhiteSpace(tenantId)
            ? "default"
            : tenantId.Trim().ToLowerInvariant();

    private static string? NormalizeOptional(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// when a collection pins an embedding module it
    /// must be a known module and enabled for the tenant, otherwise collection
    /// create/update fails with <see cref="ModuleNotEnabledException"/> (403)
    /// instead of silently pinning an unavailable provider.
    /// </summary>
    private async ValueTask GuardEmbeddingModuleEnabledAsync(
        string tenantId,
        string? embeddingModuleName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(embeddingModuleName))
        {
            return;
        }

        var normalized = NormalizeOptional(embeddingModuleName)!;
        if (_moduleRegistry is not null
            && _moduleRegistry.ListRegistered().All(descriptor =>
                !descriptor.Name.Equals(normalized, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ModuleNotEnabledException(normalized);
        }

        if (_moduleEnablementStore is not null)
        {
            var enablement = await _moduleEnablementStore.GetAsync(
                tenantId,
                normalized,
                cancellationToken);
            if (!enablement.IsEnabled)
            {
                throw new ModuleNotEnabledException(normalized);
            }
        }
    }

    private ValueTask GuardVectorStorageEnabledAsync(
        string tenantId, CancellationToken cancellationToken)
    {
        if (_moduleRegistry != null && _moduleEnablementStore != null)
        {
            return RagModuleGuard.EnsureVectorStorageEnabled(
                _moduleRegistry, _moduleEnablementStore, tenantId, cancellationToken);
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Enriches vector search results with graph-aware scores using the 4-term formula:
    /// score = (vector × 0.50) + (importance × 0.15) + (lexical × 0.10) + (graph × 0.25)
    /// where graph = fraction of query entities found in the chunk's neighbourhood.
    /// </summary>
    private async Task<IReadOnlyList<RagQueryResult>> EnrichWithGraphScoresAsync(
        IGraphDocumentStore graphStore,
        string tenantId,
        string query,
        IReadOnlyList<RagQueryResult> vectorResults,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        if (_entityExtractor is null || vectorResults.Count == 0)
        {
            return vectorResults;
        }

        // Graph re-scoring is a best-effort stage under the graph latency budget. It is all or nothing: on a failure or a
        // timeout every result keeps its plain vector score, so the ordering stays explainable.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(budget);
        try
        {
            return await EnrichCoreAsync(graphStore, tenantId, query, vectorResults, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Graph re-scoring exceeded its {Budget} budget for tenant {TenantId}; continuing with vector scores only.",
                budget,
                tenantId);
            return vectorResults;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Graph re-scoring failed for tenant {TenantId}; continuing with vector scores only.",
                tenantId);
            return vectorResults;
        }
    }

    private async Task<IReadOnlyList<RagQueryResult>> EnrichCoreAsync(
        IGraphDocumentStore graphStore,
        string tenantId,
        string query,
        IReadOnlyList<RagQueryResult> vectorResults,
        CancellationToken cancellationToken)
    {
        // Extract entities from query
        var queryEntities = await _entityExtractor!.ExtractAsync(query, tenantId, cancellationToken);
        if (queryEntities.Count == 0)
        {
            return vectorResults;
        }

        var queryEntityNames = queryEntities
            .Select(e => e.NormalizedName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var enrichedResults = new List<RagQueryResult>();

        foreach (var result in vectorResults)
        {
            // Get chunk ID from metadata
            if (!result.Metadata.TryGetValue(RagMetadataKeys.DocumentId, out var docIdObj) ||
                !result.Metadata.TryGetValue(RagMetadataKeys.ChunkIndex, out var chunkIndexObj))
            {
                enrichedResults.Add(result);
                continue;
            }

            var docId = docIdObj?.ToString();
            var chunkIndex = chunkIndexObj?.ToString();
            if (string.IsNullOrEmpty(docId) || string.IsNullOrEmpty(chunkIndex))
            {
                enrichedResults.Add(result);
                continue;
            }

            var chunkId = $"{docId}-{chunkIndex}";

            // Query graph for entities in this chunk
            var graphScore = await CalculateGraphScoreAsync(
                graphStore,
                tenantId,
                chunkId,
                queryEntityNames,
                cancellationToken);

            // Get original vector similarity from metadata
            var vectorSimilarity = result.Metadata.TryGetValue("vectorSimilarity", out var simObj) &&
                                   simObj is double sim ? sim : result.Score;
            // The same contract as the vector-only score: a similarity is a number between 0 and 1.
            vectorSimilarity = double.IsFinite(vectorSimilarity) ? Math.Clamp(vectorSimilarity, 0, 1) : 0;

            // Get importance from metadata (1 to 5, as in the vector-only score; default 3)
            var importance = result.Metadata.TryGetValue(RagMetadataKeys.Importance, out var impObj) &&
                             int.TryParse(impObj?.ToString(), out var imp) ? Math.Clamp(imp, 1, 5) : 3;
            var importanceNorm = (importance - 1) / 4.0;

            // D8: Calculate lexical score using heading match ratio
            // lexical = (termMatchRatio × 0.7) + (headingMatchRatio × 0.3)
            var lexicalScore = CalculateLexicalScore(result, query);

            // Apply 4-term formula
            var newScore = Math.Clamp(
                (vectorSimilarity * 0.50) +
                (importanceNorm * 0.15) +
                (lexicalScore * 0.10) +
                (graphScore * 0.25),
                0.0,
                1.0);

            var enrichedMetadata = new Dictionary<string, object>(result.Metadata)
            {
                ["graphScore"] = graphScore,
                ["hybridScore"] = newScore,
                ["lexicalScore"] = lexicalScore
            };

            enrichedResults.Add(new RagQueryResult(result.Content, newScore, enrichedMetadata));
        }

        // The graph term changes the scores, so the list is put in score order again (stable: equal scores keep the vector
        // order). Without it the graph signal could not change what ranks first, and the rank-based fusion read stale positions.
        return enrichedResults.OrderByDescending(result => result.Score).ToList();
    }

    /// <summary>
    /// Calculates the graph score for a chunk: fraction of query entities found in the chunk's neighbourhood.
    /// </summary>
    private async Task<double> CalculateGraphScoreAsync(
        IGraphDocumentStore graphStore,
        string tenantId,
        string chunkId,
        HashSet<string> queryEntityNames,
        CancellationToken cancellationToken)
    {
        try
        {
            // Get entities for this chunk from the graph
            var chunkEntities = await graphStore.GetChunkEntitiesAsync(
                tenantId,
                chunkId,
                cancellationToken);

            if (chunkEntities.Count == 0)
            {
                return 0.0;
            }

            var chunkEntityNames = chunkEntities
                .Select(e => e.NormalizedName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var matchCount = queryEntityNames.Count(name => chunkEntityNames.Contains(name));
            return queryEntityNames.Count > 0 ? (double)matchCount / queryEntityNames.Count : 0.0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to calculate graph score for chunk {ChunkId}", chunkId);
            return 0.0;
        }
    }

    /// <summary>
    /// D8: Calculates the lexical score using heading match ratio.
    /// lexical = (termMatchRatio × 0.7) + (headingMatchRatio × 0.3)
    /// where termMatchRatio is the fraction of query terms found in metadata text,
    /// and headingMatchRatio is the fraction of query terms found in section path.
    /// </summary>
    private static double CalculateLexicalScore(RagQueryResult result, string query)
    {
        // Whole-word tokens, exactly like the vector-only score of DefaultRagService: "cat" does not match "category" and
        // "pricing?" matches "pricing".
        var queryTerms = LexicalTokenizer.Tokenize(query)
            .Where(term => term.Length >= 2)
            .ToArray();

        if (queryTerms.Length == 0)
        {
            return 0.0;
        }

        // Get metadata text (title, description, tags)
        var metadataText = string.Join(
            " ",
            GetMetadataText(result.Metadata, RagMetadataKeys.Title),
            GetMetadataText(result.Metadata, RagMetadataKeys.Description),
            GetMetadataText(result.Metadata, RagMetadataKeys.Tags));

        // Get section path for heading match
        var sectionPath = GetMetadataText(result.Metadata, RagMetadataKeys.SectionPath);

        // Calculate term match ratio
        var metadataTokens = LexicalTokenizer.Tokenize(metadataText);
        var termMatchRatio = (double)queryTerms.Count(metadataTokens.Contains) / queryTerms.Length;

        // Calculate heading match ratio
        var sectionTokens = LexicalTokenizer.Tokenize(sectionPath);
        var headingMatchRatio = (double)queryTerms.Count(sectionTokens.Contains) / queryTerms.Length;

        // Fold into lexical term (still weighted at 0.10 overall)
        return (termMatchRatio * 0.7) + (headingMatchRatio * 0.3);
    }

    private static long CountLogicalLines(string? content)
    {
        if (string.IsNullOrEmpty(content)) return 0;
        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var lineBreaks = normalized.Count(character => character == '\n');
        return normalized.EndsWith('\n') ? lineBreaks : lineBreaks + 1;
    }

    private static string GetMetadataText(IDictionary<string, object> metadata, string key)
        => metadata.TryGetValue(key, out var value)
            ? value?.ToString() ?? string.Empty
            : string.Empty;
}
