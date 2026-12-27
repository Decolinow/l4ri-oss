using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Retrieval.Domain;

namespace Lari.AI.Core.Retrieval.Ports;

/// <summary>Creates, changes and searches the collections and documents of the knowledge base.</summary>
public interface IRagManagementService
{
    /// <summary>Creates a collection for the tenant.</summary>
    ValueTask<RagCollectionRecord> CreateCollectionAsync(
        string tenantId,
        SaveRagCollectionCommand command,
        CancellationToken cancellationToken = default);

    /// <summary>Updates the collection; <c>null</c> when the tenant has none with that id.</summary>
    ValueTask<RagCollectionRecord?> UpdateCollectionAsync(
        Guid id,
        string tenantId,
        SaveRagCollectionCommand command,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the collection with its documents; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteCollectionAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>Adds a document to the collection and ingests it.</summary>
    ValueTask<RagDocumentRecord> AddDocumentAsync(
        Guid collectionId,
        string tenantId,
        SaveRagDocumentCommand command,
        CancellationToken cancellationToken = default);

    /// <summary>Adds a document and ingests it with the given chunking options.</summary>
    ValueTask<RagDocumentRecord> AddDocumentAsync(
        Guid collectionId,
        string tenantId,
        SaveRagDocumentCommand command,
        ChunkingOptions? chunkingOptions,
        CancellationToken cancellationToken = default);

    /// <summary>Replaces the content of the document; <c>null</c> when the tenant has none with that id.</summary>
    ValueTask<RagDocumentRecord?> UpdateDocumentAsync(
        Guid id,
        string tenantId,
        SaveRagDocumentCommand command,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Same as the overload without options; a non-null <paramref name="chunkingOptions"/> replaces the chunking the document is
    /// indexed with (the replace of a duplicate upload re-indexes the existing document with the new options).
    /// </summary>
    ValueTask<RagDocumentRecord?> UpdateDocumentAsync(
        Guid id,
        string tenantId,
        SaveRagDocumentCommand command,
        ChunkingOptions? chunkingOptions,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the document and its chunks; <c>false</c> when there was none.</summary>
    ValueTask<bool> DeleteDocumentAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finishes the delete of every document of the tenant that a failed delete left in <see cref="RagDocumentStatus.Deleting"/>.
    /// One failing document is logged and does not stop the others. When a <see cref="IRagCleanupStore"/> is registered, the
    /// pass also processes the tenant's durable collection cleanup tasks (up to 50 per pass; a task that failed 20 times is
    /// logged at error level and kept). Returns the number of documents whose delete and cleanup tasks that completed.
    /// </summary>
    ValueTask<int> ReconcileDeletionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Puts a <see cref="RagDocumentStatus.Failed"/> document back into <see cref="RagDocumentStatus.Processing"/> with
    /// <c>Attempt = 0</c>, no error and no claim, so the ingestion recovery worker indexes it again from its stored content.
    /// Returns the updated record, or null when the document is unknown or belongs to another tenant. Throws
    /// <see cref="RagDocumentNotRetryableException"/> when the document is not Failed. The default throws
    /// <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<RagDocumentRecord?> RetryDocumentAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support retrying failed documents.");

    /// <summary>
    /// Re-extracts only the knowledge graph of a <see cref="RagDocumentStatus.Ready"/> document (typically one flagged
    /// <c>graph_incomplete</c>) from its already indexed chunks: no new embeddings, the vectors and the keyword index are not
    /// touched. The call validates, marks the document as rebuilding (<see cref="RagDocumentRecord.GraphRebuildUntil"/>), starts the
    /// rebuild in the background and returns the marked record; the document stays <c>Ready</c> and searchable throughout. The
    /// background run reads the stored chunk texts from the vector store, extracts entities with the same quality filter and
    /// minimum-mentions rule as ingestion, replaces the document's graph nodes and edges, and clears
    /// <see cref="RagDocumentRecord.Warning"/> on success; on failure (also a spent budget) the warning stays or is set again and the
    /// cause is logged. The entity-extraction usage is attributed to the requesting user and the collection name. Returns null when
    /// the document is unknown or belongs to another tenant. Throws <see cref="RagGraphRebuildNotPossibleException"/> when the
    /// document is not Ready, the tenant has no graph store or extractor, or a rebuild is already running. The default throws
    /// <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<RagDocumentRecord?> RebuildGraphAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support rebuilding the knowledge graph of a document.");

    /// <summary>
    /// One recovery pass over the tenant's <see cref="RagDocumentStatus.Processing"/> documents: claims those whose claim has
    /// expired (or that nobody holds) and are not backed off, runs their ingestion from the stored content and indexing
    /// options, and records the outcome (<c>Ready</c>, a scheduled retry, or <c>Failed</c>). Returns the number of
    /// documents that became <c>Ready</c>. Throws <see cref="NotSupportedException"/> when the catalog cannot claim
    /// documents. The default throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<int> RecoverIngestionAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support ingestion recovery.");

    /// <summary>
    /// Reads back from the vector store the chunks that the catalog lists for every <see cref="RagDocumentStatus.Ready"/> document of
    /// the collection and reports the documents with a chunk the store does not hold. Nothing is changed. Returns null when the
    /// collection is unknown or belongs to another tenant. The default throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<RagVectorCheck?> CheckVectorsAsync(
        Guid collectionId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support checking the vectors of a collection.");

    /// <summary>
    /// Indexes the <see cref="RagDocumentStatus.Ready"/> documents of the collection again from the content stored in the catalog, for a
    /// vector store that lost its data while the catalog kept the documents. With <paramref name="missingOnly"/> (the default) only the
    /// documents that <see cref="CheckVectorsAsync"/> reports as missing vectors are indexed; otherwise every Ready document is. Each
    /// document goes back to <see cref="RagDocumentStatus.Processing"/> and is indexed in this call, with the same retry policy as the
    /// recovery worker; the chunks it listed are removed first. The embedding usage is attributed to the requesting user. Returns null
    /// when the collection is unknown or belongs to another tenant. Throws <see cref="NotSupportedException"/> when the catalog cannot
    /// claim documents. The default throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<RagReindexResult?> ReindexCollectionAsync(
        Guid collectionId,
        string tenantId,
        bool missingOnly = true,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support re-indexing a collection.");

    /// <summary>Searches the collection and returns up to <paramref name="limit"/> results.</summary>
    ValueTask<IReadOnlyList<RagQueryResult>> SearchAsync(
        Guid collectionId,
        string tenantId,
        string query,
        int limit = 5,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches a collection by name. When <paramref name="agentId"/> is set, the search policy of that agent
    /// (agent-bound policy, then collection configuration, then module default) governs the whole search: sources,
    /// fusion, reranking, HyDE, result cap and query log. The tenant scopes the policy lookup.
    /// </summary>
    ValueTask<IReadOnlyList<RagQueryResult>> SearchCollectionAsync(
        string collectionName,
        string tenantId,
        string query,
        int limit = 5,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches like <see cref="SearchCollectionAsync"/> and keeps only chunks whose metadata equals every entry of
    /// <paramref name="metadata"/>, returning up to <paramref name="limit"/> of them. The default implementation asks
    /// <see cref="SearchCollectionAsync"/> for four times as many and filters the answer, so it may return fewer than exist.
    /// </summary>
    async ValueTask<IReadOnlyList<RagQueryResult>> SearchCollectionByMetadataAsync(
        string collectionName,
        string tenantId,
        string query,
        IReadOnlyDictionary<string, string> metadata,
        int limit = 5,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
    {
        var found = await SearchCollectionAsync(
            collectionName, tenantId, query, Math.Min(100, Math.Max(1, limit) * 4), agentId, cancellationToken);
        return found
            .Where(result => metadata.All(pair => result.Metadata.TryGetValue(pair.Key, out var value)
                && string.Equals(value?.ToString(), pair.Value, StringComparison.Ordinal)))
            .Take(Math.Max(1, limit))
            .ToList();
    }

    /// <summary>
    /// Searches like <see cref="SearchCollectionAsync"/> and also reports how the search ran: the sources that answered, the stages
    /// that failed or were skipped, and the results the score floor removed. The default implementation runs
    /// <see cref="SearchCollectionAsync"/> and reports nothing (<see cref="RagSearchSummary.Empty"/>), so implementers written before it
    /// existed keep compiling.
    /// </summary>
    async ValueTask<RagSearchOutcome> SearchCollectionWithSummaryAsync(
        string collectionName,
        string tenantId,
        string query,
        int limit = 5,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
        => new(
            await SearchCollectionAsync(collectionName, tenantId, query, limit, agentId, cancellationToken),
            RagSearchSummary.Empty);

    /// <summary>
    /// Searches a collection as <paramref name="agentId"/> would (or with the default settings when null), optionally only in the
    /// documents <paramref name="filter"/> keeps, and says why each result ranked. The default throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<RagExplainedOutcome> SearchExplainedAsync(
        Guid collectionId,
        string tenantId,
        string query,
        int limit = 5,
        AgentId? agentId = null,
        RagDocumentFilter? filter = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} does not support explained search.");

    /// <summary>
    /// The settings a search of the collection runs with, for the agent when given. The default throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<RagSearchSettings> GetSearchSettingsAsync(
        Guid collectionId,
        string tenantId,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} does not support reading the effective search settings.");

    /// <summary>
    /// Searches like <see cref="SearchCollectionWithSummaryAsync"/>, only in the documents <paramref name="filter"/> keeps. The default
    /// throws <see cref="NotSupportedException"/>.
    /// </summary>
    ValueTask<RagSearchOutcome> SearchCollectionFilteredAsync(
        string collectionName,
        string tenantId,
        string query,
        RagDocumentFilter filter,
        int limit = 5,
        AgentId? agentId = null,
        CancellationToken cancellationToken = default)
        => throw new NotSupportedException($"{GetType().Name} does not support filtered search.");

    /// <summary>
    /// Searches inside one document. <paramref name="agentId"/> has the same meaning as for
    /// <see cref="SearchCollectionAsync"/>.
    /// </summary>
    ValueTask<(RagDocumentRecord Document, IReadOnlyList<RagQueryResult> Results)>
        SearchDocumentAsync(
            Guid documentId,
            string tenantId,
            string query,
            int limit = 5,
            AgentId? agentId = null,
            CancellationToken cancellationToken = default);
}
