using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Rag;

/// <summary>
/// MongoDB <see cref="IRagCatalogStore"/> over the <c>rag_collections</c> and <c>rag_documents</c> collections. Every
/// operation is tenant-scoped, and upserts match the tenant in the replace filter so a record cannot be overwritten by
/// another tenant. It also implements <see cref="IMongoCollectionMigration"/> to create its indexes at host startup.
/// The store is stateless apart from the collection handles, so a single instance is safe to share across threads.
/// </summary>
public sealed class MongoRagCatalogStore : IRagCatalogStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<RagCollectionRecord> _collections;
    private readonly IMongoCollection<RagDocumentRecord> _documents;

    /// <summary>Binds the <c>rag_collections</c> and <c>rag_documents</c> collections of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database holding the RAG catalog collections.</param>
    public MongoRagCatalogStore(IMongoDatabase database)
    {
        _collections = database.GetCollection<RagCollectionRecord>("rag_collections");
        _documents = database.GetCollection<RagDocumentRecord>("rag_documents");
    }

    /// <summary>
    /// Creates the catalog indexes: unique <c>(TenantId, Name)</c> on collections; <c>(TenantId, CollectionId)</c>,
    /// <c>(TenantId, Status, UpdatedAt)</c> and <c>(Status, Warning)</c> on documents, plus a unique partial
    /// <c>(CollectionId, ContentHash)</c> index on documents (only rows whose hash is a string, so legacy rows without a hash are
    /// exempt). The build fails with the server's duplicate-key error when a collection already holds two documents with the same hash.
    /// </summary>
    /// <param name="cancellationToken">Cancels the index creation calls.</param>
    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        await _collections.Indexes.CreateOneAsync(
            new CreateIndexModel<RagCollectionRecord>(
                Builders<RagCollectionRecord>.IndexKeys
                    .Ascending(collection => collection.TenantId)
                    .Ascending(collection => collection.Name),
                new CreateIndexOptions { Unique = true }),
            cancellationToken: cancellationToken);
        await _documents.Indexes.CreateOneAsync(
            new CreateIndexModel<RagDocumentRecord>(
                Builders<RagDocumentRecord>.IndexKeys
                    .Ascending(document => document.TenantId)
                    .Ascending(document => document.CollectionId)),
            cancellationToken: cancellationToken);
        await _documents.Indexes.CreateOneAsync(
            new CreateIndexModel<RagDocumentRecord>(
                Builders<RagDocumentRecord>.IndexKeys
                    .Ascending(document => document.TenantId)
                    .Ascending(document => document.Status)
                    .Ascending(document => document.UpdatedAt)),
            cancellationToken: cancellationToken);

        await _documents.Indexes.CreateOneAsync(
            new CreateIndexModel<RagDocumentRecord>(
                StatusWarningKeys(),
                new CreateIndexOptions { Name = StatusWarningIndexName }),
            cancellationToken: cancellationToken);

        // One document per content in a collection. Partial: a row without a hash (stored before the member existed) is
        // outside the index. A host whose collection already holds two documents with the same hash must delete one first;
        // the index build fails with the server's duplicate-key error otherwise.
        await _documents.Indexes.CreateOneAsync(
            new CreateIndexModel<RagDocumentRecord>(
                Builders<RagDocumentRecord>.IndexKeys
                    .Ascending(document => document.CollectionId)
                    .Ascending(document => document.ContentHash),
                new CreateIndexOptions<RagDocumentRecord>
                {
                    Name = ContentHashIndexName,
                    Unique = true,
                    PartialFilterExpression = Builders<RagDocumentRecord>.Filter.Type(document => document.ContentHash, BsonType.String)
                }),
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Serves <see cref="CountDocumentsAsync"/>, the installation-wide counts by status (and by the <c>graph_incomplete</c> warning) that the
    /// <c>rag.documents</c> gauge reads. Those filters carry no tenant or collection, and a MongoDB index is used only when the query
    /// starts with its leading field, so none of the indexes above can serve them (each is a collection scan without this one).
    /// </summary>
    internal const string StatusWarningIndexName = "ix_rag_documents_status_warning";

    private const string ContentHashIndexName = "ux_rag_documents_collection_content_hash";

    internal static IndexKeysDefinition<RagDocumentRecord> StatusWarningKeys()
        => Builders<RagDocumentRecord>.IndexKeys
            .Ascending(document => document.Status)
            .Ascending(document => document.Warning);

    /// <inheritdoc />
    public async ValueTask<RagCollectionRecord?> GetCollectionAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _collections.Find(collection =>
                collection.Id == id
                && collection.TenantId == tenantId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>Collections are returned sorted by <see cref="RagCollectionRecord.Name"/>.</remarks>
    public async ValueTask<IReadOnlyList<RagCollectionRecord>> ListCollectionsAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _collections.Find(collection => collection.TenantId == tenantId)
            .SortBy(collection => collection.Name)
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    /// <exception cref="UnauthorizedAccessException">A collection with the same id already exists under another tenant.</exception>
    public async ValueTask UpsertCollectionAsync(
        RagCollectionRecord collection,
        CancellationToken cancellationToken = default)
    {
        // Matching the tenant in the replace filter makes the ownership check atomic: a record with the same id and
        // another tenant does not match, so the upsert tries to insert a second one and the unique _id index rejects it.
        try
        {
            await _collections.ReplaceOneAsync(
                current =>
                    current.Id == collection.Id
                    && current.TenantId == collection.TenantId,
                collection,
                new ReplaceOptions { IsUpsert = true },
                cancellationToken);
        }
        catch (MongoWriteException exception) when (IsIdCollision(exception))
        {
            throw new UnauthorizedAccessException("The collection belongs to another tenant and cannot be overwritten.", exception);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The documents of the collection are deleted first and the collection record second, as two separate non-transactional
    /// calls. A crash in between leaves an empty but still registered collection rather than orphaned documents.
    /// </remarks>
    public async ValueTask<bool> DeleteCollectionAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        // these are two separate, non-transactional
        // Mongo calls (no distributed transaction across the catalog and the
        // vector store either — that poly-store gap remains a known limitation).
        // Documents are now deleted *before* the collection record: a crash
        // between the two calls leaves an empty-but-still-registered collection
        // (harmless — callers already tolerate an empty collection) instead of
        // the previous ordering's orphaned documents pointing at a
        // no-longer-registered collection.
        await _documents.DeleteManyAsync(
            document =>
                document.CollectionId == id
                && document.TenantId == tenantId,
            cancellationToken);

        var deleted = await _collections.DeleteOneAsync(
            collection =>
                collection.Id == id
                && collection.TenantId == tenantId,
            cancellationToken);

        return deleted.DeletedCount > 0;
    }

    /// <inheritdoc />
    public async ValueTask<RagDocumentRecord?> GetDocumentAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _documents.Find(document =>
                document.Id == id
                && document.TenantId == tenantId)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>Documents are returned newest first, by <see cref="RagDocumentRecord.UpdatedAt"/> descending.</remarks>
    public async ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsAsync(
        Guid collectionId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => await _documents.Find(document =>
                document.CollectionId == collectionId
                && document.TenantId == tenantId)
            .SortByDescending(document => document.UpdatedAt)
            .ToListAsync(cancellationToken);

    /// <inheritdoc />
    /// <exception cref="UnauthorizedAccessException">A document with the same id already exists under another tenant.</exception>
    /// <exception cref="RagDuplicateDocumentException">
    /// Another document of the same collection already has the same <see cref="RagDocumentRecord.ContentHash"/>
    /// (violation of the unique content-hash index).
    /// </exception>
    public async ValueTask UpsertDocumentAsync(
        RagDocumentRecord document,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _documents.ReplaceOneAsync(
                current =>
                    current.Id == document.Id
                    && current.TenantId == document.TenantId,
                document,
                new ReplaceOptions { IsUpsert = true },
                cancellationToken);
        }
        catch (MongoWriteException exception) when (IsIdCollision(exception))
        {
            throw new UnauthorizedAccessException("The document belongs to another tenant and cannot be overwritten.", exception);
        }
        catch (MongoWriteException exception) when (IsContentHashCollision(exception) && document.ContentHash is { } hash)
        {
            var other = await _documents.Find(current =>
                    current.CollectionId == document.CollectionId
                    && current.ContentHash == hash
                    && current.Id != document.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (other is null)
            {
                throw;
            }

            throw new RagDuplicateDocumentException(document.CollectionId, hash, other.Id, other.Title, other.Status);
        }
    }

    private static bool IsContentHashCollision(MongoWriteException exception)
        => exception.WriteError?.Category == ServerErrorCategory.DuplicateKey
            && exception.WriteError.Message.Contains(ContentHashIndexName, StringComparison.Ordinal);

    /// <inheritdoc />
    /// <remarks>
    /// Implemented as a single <c>FindOneAndUpdate</c> that checks the conditions and writes <c>ClaimedBy</c> and
    /// <c>ClaimExpiresAt</c> (<c>now + lease</c>) atomically, so two concurrent claims cannot both succeed. Returns the
    /// document after the update, or <c>null</c> when no document matched.
    /// </remarks>
    public async ValueTask<RagDocumentRecord?> TryClaimDocumentAsync(
        Guid id,
        string tenantId,
        string claimedBy,
        DateTimeOffset now,
        TimeSpan lease,
        CancellationToken cancellationToken = default)
    {
        var filter = Builders<RagDocumentRecord>.Filter;

        // One FindOneAndUpdate evaluates every condition and writes the claim atomically, so two concurrent claims on
        // the same document cannot both succeed.
        return await _documents.FindOneAndUpdateAsync(
            filter.Eq(document => document.Id, id)
                & filter.Eq(document => document.TenantId, tenantId)
                & filter.Eq(document => document.Status, RagDocumentStatus.Processing)
                & filter.Or(
                    filter.Eq(document => document.NextAttemptAt, null),
                    filter.Lte(document => document.NextAttemptAt, (DateTimeOffset?)now))
                & filter.Or(
                    filter.Eq(document => document.ClaimExpiresAt, null),
                    filter.Lte(document => document.ClaimExpiresAt, (DateTimeOffset?)now)),
            Builders<RagDocumentRecord>.Update
                .Set(document => document.ClaimedBy, claimedBy)
                .Set(document => document.ClaimExpiresAt, (DateTimeOffset?)(now + lease)),
            new FindOneAndUpdateOptions<RagDocumentRecord> { ReturnDocument = ReturnDocument.After },
            cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Counts every tenant together, issuing two count queries per status (<c>Processing</c>, <c>Ready</c>, <c>Failed</c>):
    /// the total and the number with warning <c>graph_incomplete</c>. Zero counts are omitted.
    /// </remarks>
    public async ValueTask<IReadOnlyList<RagDocumentCount>> CountDocumentsAsync(CancellationToken cancellationToken = default)
    {
        // Two counts per status instead of a pipeline over the typed record: the figure is read at most once a minute.
        var counts = new List<RagDocumentCount>();
        foreach (var status in new[] { RagDocumentStatus.Processing, RagDocumentStatus.Ready, RagDocumentStatus.Failed })
        {
            var total = await _documents.CountDocumentsAsync(document => document.Status == status, cancellationToken: cancellationToken);
            var incomplete = await _documents.CountDocumentsAsync(
                document => document.Status == status && document.Warning == "graph_incomplete",
                cancellationToken: cancellationToken);
            if (total - incomplete > 0) counts.Add(new RagDocumentCount(status, false, total - incomplete));
            if (incomplete > 0) counts.Add(new RagDocumentCount(status, true, incomplete));
        }

        return counts;
    }

    /// <inheritdoc />
    /// <remarks>Returns an empty list without querying when <paramref name="limit"/> is zero or negative.</remarks>
    public async ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsByStatusAsync(
        string tenantId,
        RagDocumentStatus status,
        int limit,
        CancellationToken cancellationToken = default)
        => limit <= 0
            ? []
            : await _documents.Find(document =>
                    document.TenantId == tenantId
                    && document.Status == status)
                .SortBy(document => document.UpdatedAt)
                .Limit(limit)
                .ToListAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>A single conditional <c>UpdateOne</c>; the result is whether a document matched.</remarks>
    public async ValueTask<bool> RenewClaimAsync(
        Guid id,
        string tenantId,
        string claimedBy,
        DateTimeOffset expiresAt,
        int chunksDone,
        CancellationToken cancellationToken = default)
    {
        var result = await _documents.UpdateOneAsync(
            document =>
                document.Id == id
                && document.TenantId == tenantId
                && document.Status == RagDocumentStatus.Processing
                && document.ClaimedBy == claimedBy,
            Builders<RagDocumentRecord>.Update
                .Set(document => document.ClaimExpiresAt, (DateTimeOffset?)expiresAt)
                .Set(document => document.ChunksDone, chunksDone),
            cancellationToken: cancellationToken);
        return result.MatchedCount > 0;
    }

    /// <summary>A duplicate key on <c>_id</c> (not on another unique index such as the collection name).</summary>
    private static bool IsIdCollision(MongoWriteException exception)
        => exception.WriteError?.Category == ServerErrorCategory.DuplicateKey
            && exception.WriteError.Message.Contains("_id_", StringComparison.Ordinal);

    /// <inheritdoc />
    public async ValueTask<bool> DeleteDocumentAsync(
        Guid id,
        string tenantId,
        CancellationToken cancellationToken = default)
        => (await _documents.DeleteOneAsync(
            document =>
                document.Id == id
                && document.TenantId == tenantId,
            cancellationToken)).DeletedCount > 0;
}
