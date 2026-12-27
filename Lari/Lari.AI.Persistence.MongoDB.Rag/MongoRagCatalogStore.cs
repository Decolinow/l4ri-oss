using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.MongoDB.Migrations;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Lari.AI.Persistence.MongoDB.Rag;

/// <summary>
/// MongoDB <see cref="IRagCatalogStore"/> over the <c>rag_collections</c>, <c>rag_documents</c> and <c>rag_document_contents</c>
/// collections. The extracted text of a document (and of the version an update keeps) is stored in <c>rag_document_contents</c>,
/// apart from its record; a row written with the text inside the record is read as it is, and its text moves on its next write. Every
/// operation is tenant-scoped, and upserts match the tenant in the replace filter so a record cannot be overwritten by
/// another tenant. It also implements <see cref="IMongoCollectionMigration"/> to create its indexes at host startup.
/// The store is stateless apart from the collection handles, so a single instance is safe to share across threads.
/// </summary>
public sealed class MongoRagCatalogStore : IRagCatalogStore, IMongoCollectionMigration
{
    private readonly IMongoCollection<RagCollectionRecord> _collections;
    private readonly IMongoCollection<RagDocumentRecord> _documents;
    private readonly IMongoCollection<BsonDocument> _rows;
    private readonly IMongoCollection<BsonDocument> _contents;

    private const string ContentField = "Content";
    private const string ContentRefField = "ContentRef";
    private const string PreviousVersionField = "PreviousVersion";
    private const int ReadAttempts = 5;

    /// <summary>Binds the <c>rag_collections</c>, <c>rag_documents</c> and <c>rag_document_contents</c> collections of the given database; no I/O happens until a method is called.</summary>
    /// <param name="database">The MongoDB database holding the RAG catalog collections.</param>
    public MongoRagCatalogStore(IMongoDatabase database)
    {
        _collections = database.GetCollection<RagCollectionRecord>("rag_collections");
        _documents = database.GetCollection<RagDocumentRecord>("rag_documents");
        _rows = database.GetCollection<BsonDocument>("rag_documents");
        _contents = database.GetCollection<BsonDocument>("rag_document_contents");
    }

    /// <summary>
    /// Creates the catalog indexes: unique <c>(TenantId, Name)</c> on collections; <c>(TenantId, CollectionId)</c>,
    /// <c>(TenantId, Status, UpdatedAt)</c> and <c>(Status, Warning)</c> on documents, plus a unique partial
    /// <c>(CollectionId, ContentHash)</c> index on documents (only rows whose hash is a string, so legacy rows without a hash are
    /// exempt), and <c>(TenantId, CollectionId)</c> on document texts. The build fails with the server's duplicate-key error when a collection already holds two documents with the same hash.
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

        await _contents.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("TenantId").Ascending("CollectionId")),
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
    /// The documents of the collection (then their texts) are deleted first and the collection record second, as separate
    /// non-transactional calls. A crash in between leaves an empty but still registered collection rather than orphaned documents.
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
        await _contents.DeleteManyAsync(
            Builders<BsonDocument>.Filter.Eq("TenantId", tenantId)
                & Builders<BsonDocument>.Filter.Eq("CollectionId", id.ToString()),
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
    {
        var filter = Render(document => document.Id == id && document.TenantId == tenantId);
        for (var attempt = 0; attempt < ReadAttempts; attempt++)
        {
            var row = await _rows.Find(filter).FirstOrDefaultAsync(cancellationToken);
            if (row is null)
            {
                return null;
            }

            if ((await HydrateAsync([row], cancellationToken))[0] is { } document)
            {
                return document;
            }
        }

        throw new InvalidOperationException($"The stored text of document '{id}' is missing.");
    }

    /// <inheritdoc />
    /// <remarks>Documents are returned newest first, by <see cref="RagDocumentRecord.UpdatedAt"/> descending.</remarks>
    public async ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsAsync(
        Guid collectionId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => await ReadManyAsync(
            await _rows.Find(Render(document => document.CollectionId == collectionId && document.TenantId == tenantId))
                .Sort(Builders<BsonDocument>.Sort.Descending("UpdatedAt"))
                .ToListAsync(cancellationToken),
            tenantId,
            cancellationToken);

    /// <inheritdoc />
    /// <remarks>The text is not read from the server.</remarks>
    public async ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentSummariesAsync(
        Guid collectionId,
        string tenantId,
        CancellationToken cancellationToken = default)
        => (await _documents.Find(document =>
                    document.CollectionId == collectionId
                    && document.TenantId == tenantId)
                .SortByDescending(document => document.UpdatedAt)
                .Project<RagDocumentRecord>(Builders<RagDocumentRecord>.Projection
                    // Rows written before the text was stored apart hold it inline.
                    .Exclude(document => document.Content)
                    .Exclude("PreviousVersion.Content"))
                .ToListAsync(cancellationToken))
            .Select(document => document with
            {
                Content = string.Empty,
                PreviousVersion = document.PreviousVersion is { } previous ? previous with { Content = string.Empty } : null
            })
            .ToArray();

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
        // The text goes first, under ids that belong to this write only, so a reader never sees a record whose text is not there yet
        // and two concurrent writers never share (or delete) each other's text.
        var (row, texts) = Separate(document);
        if (texts.Count > 0)
        {
            await _contents.InsertManyAsync(texts, cancellationToken: cancellationToken);
        }

        BsonDocument? replaced;
        try
        {
            replaced = await _rows.FindOneAndReplaceAsync(
                Render(current => current.Id == document.Id && current.TenantId == document.TenantId),
                row,
                new FindOneAndReplaceOptions<BsonDocument> { IsUpsert = true, ReturnDocument = ReturnDocument.Before },
                cancellationToken);
        }
        catch (MongoException exception) when (IsDuplicateKey(exception, "_id_"))
        {
            await DeleteTextsAsync(texts.Select(text => text["_id"].AsString));
            throw new UnauthorizedAccessException("The document belongs to another tenant and cannot be overwritten.", exception);
        }
        catch (MongoException exception) when (IsDuplicateKey(exception, ContentHashIndexName) && document.ContentHash is { } hash)
        {
            await DeleteTextsAsync(texts.Select(text => text["_id"].AsString));
            var other = await _documents.Find(current =>
                    current.CollectionId == document.CollectionId
                    && current.ContentHash == hash
                    && current.Id != document.Id)
                .Project<RagDocumentRecord>(Builders<RagDocumentRecord>.Projection.Exclude(current => current.Content))
                .FirstOrDefaultAsync(cancellationToken);
            if (other is null)
            {
                throw;
            }

            throw new RagDuplicateDocumentException(document.CollectionId, hash, other.Id, other.Title, other.Status);
        }

        if (replaced is not null)
        {
            await DeleteTextsAsync(ContentRefs(replaced));
        }
    }

    private static bool IsDuplicateKey(MongoException exception, string index)
        => exception switch
        {
            MongoCommandException command => command.Code == 11000 && command.ErrorMessage.Contains(index, StringComparison.Ordinal),
            MongoWriteException { WriteError: { Category: ServerErrorCategory.DuplicateKey } error }
                => error.Message.Contains(index, StringComparison.Ordinal),
            _ => false
        };

    private FilterDefinition<BsonDocument> Render(FilterDefinition<RagDocumentRecord> filter)
        => filter.Render(new RenderArgs<RagDocumentRecord>(
            _documents.DocumentSerializer, _documents.Settings.SerializerRegistry));

    private FilterDefinition<BsonDocument> Render(System.Linq.Expressions.Expression<Func<RagDocumentRecord, bool>> filter)
        => Render(Builders<RagDocumentRecord>.Filter.Where(filter));

    /// <summary>The record and, when there is one, the version it keeps.</summary>
    private static IEnumerable<BsonDocument> Versions(BsonDocument row)
    {
        yield return row;
        if (row.TryGetValue(PreviousVersionField, out var previous) && previous is BsonDocument kept)
        {
            yield return kept;
        }
    }

    private static IEnumerable<string> ContentRefs(BsonDocument row)
        => Versions(row)
            .Where(version => version.Contains(ContentRefField))
            .Select(version => version[ContentRefField].AsString);

    private static (BsonDocument Row, List<BsonDocument> Texts) Separate(RagDocumentRecord document)
    {
        var row = document.ToBsonDocument();
        var texts = new List<BsonDocument>();
        foreach (var version in Versions(row))
        {
            if (!version.TryGetValue(ContentField, out var content) || content is not BsonString { Value.Length: > 0 })
            {
                continue;
            }

            var id = Guid.NewGuid().ToString("N");
            texts.Add(new BsonDocument
            {
                { "_id", id },
                { "TenantId", document.TenantId },
                { "CollectionId", document.CollectionId.ToString() },
                { ContentField, content }
            });
            version[ContentField] = string.Empty;
            version[ContentRefField] = id;
        }

        return (row, texts);
    }

    /// <summary>
    /// Puts the texts back into the rows. A result is null when a text of its row is gone: the record was replaced or deleted after
    /// it was read, and the caller reads it again.
    /// </summary>
    private async Task<RagDocumentRecord?[]> HydrateAsync(IReadOnlyList<BsonDocument> rows, CancellationToken cancellationToken)
    {
        var refs = rows.SelectMany(ContentRefs).ToArray();
        var texts = refs.Length == 0
            ? []
            : (await _contents.Find(Builders<BsonDocument>.Filter.In("_id", refs)).ToListAsync(cancellationToken))
                .ToDictionary(text => text["_id"].AsString, text => text[ContentField], StringComparer.Ordinal);

        var documents = new RagDocumentRecord?[rows.Count];
        for (var index = 0; index < rows.Count; index++)
        {
            var complete = true;
            foreach (var version in Versions(rows[index]).Where(version => version.Contains(ContentRefField)))
            {
                if (texts.TryGetValue(version[ContentRefField].AsString, out var content))
                {
                    version[ContentField] = content;
                }
                else
                {
                    complete = false;
                }
            }

            if (complete)
            {
                documents[index] = BsonSerializer.Deserialize<RagDocumentRecord>(rows[index]);
            }
        }

        return documents;
    }

    /// <summary>Hydrates listed rows; one that changed meanwhile is read again, and one that is gone is left out.</summary>
    private async Task<IReadOnlyList<RagDocumentRecord>> ReadManyAsync(
        IReadOnlyList<BsonDocument> rows, string tenantId, CancellationToken cancellationToken)
    {
        var hydrated = await HydrateAsync(rows, cancellationToken);
        var documents = new List<RagDocumentRecord>(rows.Count);
        for (var index = 0; index < rows.Count; index++)
        {
            var document = hydrated[index]
                ?? await GetDocumentAsync(rows[index]["_id"].AsGuid, tenantId, cancellationToken);
            if (document is not null)
            {
                documents.Add(document);
            }
        }

        return documents;
    }

    // Not cancellable: the record no longer points at these texts, so nothing else would ever remove them.
    private async Task DeleteTextsAsync(IEnumerable<string> ids)
    {
        var list = ids.ToArray();
        if (list.Length > 0)
        {
            await _contents.DeleteManyAsync(Builders<BsonDocument>.Filter.In("_id", list), CancellationToken.None);
        }
    }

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
        var claimed = await _rows.FindOneAndUpdateAsync(
            Render(filter.Eq(document => document.Id, id)
                & filter.Eq(document => document.TenantId, tenantId)
                & filter.Eq(document => document.Status, RagDocumentStatus.Processing)
                & filter.Or(
                    filter.Eq(document => document.NextAttemptAt, null),
                    filter.Lte(document => document.NextAttemptAt, (DateTimeOffset?)now))
                & filter.Or(
                    filter.Eq(document => document.ClaimExpiresAt, null),
                    filter.Lte(document => document.ClaimExpiresAt, (DateTimeOffset?)now))),
            Builders<RagDocumentRecord>.Update
                .Set(document => document.ClaimedBy, claimedBy)
                .Set(document => document.ClaimExpiresAt, (DateTimeOffset?)(now + lease))
                .Render(new RenderArgs<RagDocumentRecord>(_documents.DocumentSerializer, _documents.Settings.SerializerRegistry))
                .AsBsonDocument,
            new FindOneAndUpdateOptions<BsonDocument> { ReturnDocument = ReturnDocument.After },
            cancellationToken);
        if (claimed is null)
        {
            return null;
        }

        return (await HydrateAsync([claimed], cancellationToken))[0]
            ?? await GetDocumentAsync(id, tenantId, cancellationToken);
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
            : await ReadManyAsync(
                await _rows.Find(Render(document => document.TenantId == tenantId && document.Status == status))
                    .Sort(Builders<BsonDocument>.Sort.Ascending("UpdatedAt"))
                    .Limit(limit)
                    .ToListAsync(cancellationToken),
                tenantId,
                cancellationToken);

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
    {
        var deleted = await _rows.FindOneAndDeleteAsync(
            Render(document => document.Id == id && document.TenantId == tenantId),
            cancellationToken: cancellationToken);
        if (deleted is null)
        {
            return false;
        }

        await DeleteTextsAsync(ContentRefs(deleted));
        return true;
    }
}
