using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Persistence.PostgreSql.Shared;
using Npgsql;
using NpgsqlTypes;

namespace Lari.AI.Persistence.PostgreSql.Retrieval;

/// <summary>
/// PostgreSQL <see cref="IRagCatalogStore"/> over <c>lari_rag_collections</c> and <c>lari_rag_documents</c>. A record is a
/// JSONB document under the columns the queries use. The ingestion claim (<c>claimed_by</c>, <c>claim_expires_at</c>) and the
/// progress (<c>chunks_done</c>) are changed in place by single statements, so those three columns are authoritative and are
/// overlaid on the record when it is read; the rest of the record is the JSON written by the last upsert.
/// A record id belongs to one tenant: an upsert that finds the id under another tenant throws
/// <see cref="UnauthorizedAccessException"/>, as the MongoDB store does.
/// </summary>
public sealed class PostgresRagCatalogStore : PostgresStoreBase, IRagCatalogStore
{
    private const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS lari_rag_collections (
            collection_id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            name TEXT NOT NULL,
            updated_at TIMESTAMPTZ NOT NULL,
            data JSONB NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_rag_collections_tenant_name ON lari_rag_collections (tenant_id, name);
        CREATE TABLE IF NOT EXISTS lari_rag_documents (
            document_id UUID PRIMARY KEY,
            tenant_id TEXT NOT NULL,
            collection_id UUID NOT NULL,
            status INT NOT NULL,
            updated_at TIMESTAMPTZ NOT NULL,
            attempt INT NOT NULL DEFAULT 0,
            next_attempt_at TIMESTAMPTZ NULL,
            claimed_by TEXT NULL,
            claim_expires_at TIMESTAMPTZ NULL,
            chunks_done INT NOT NULL DEFAULT 0,
            content_hash TEXT NULL,
            data JSONB NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_lari_rag_documents_collection_hash ON lari_rag_documents (collection_id, content_hash) WHERE content_hash IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_lari_rag_documents_collection ON lari_rag_documents (tenant_id, collection_id, updated_at DESC);
        CREATE INDEX IF NOT EXISTS ix_lari_rag_documents_status ON lari_rag_documents (tenant_id, status, updated_at);
        """;

    private const string DocumentColumns = "data, claimed_by, claim_expires_at, chunks_done";

    /// <summary>Creates the store over the given data source; the <c>lari_rag_collections</c> and <c>lari_rag_documents</c> tables and their indexes are created is created on first use.</summary>
    /// <param name="dataSource">The Npgsql data source the store opens its connections from.</param>
    public PostgresRagCatalogStore(NpgsqlDataSource dataSource)
        : base(dataSource, CreateTableSql)
    {
    }

    /// <inheritdoc />
    /// <remarks>Matched by id and exact tenant id.</remarks>
    public async ValueTask<RagCollectionRecord?> GetCollectionAsync(
        Guid id, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_rag_collections WHERE collection_id = @id AND tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", tenantId);
        return await command.ExecuteScalarAsync(cancellationToken) is string json
            ? Deserialize<RagCollectionRecord>(json)
            : null;
    }

    /// <inheritdoc />
    /// <remarks>Ordered by name with the <c>C</c> collation, then by id.</remarks>
    public async ValueTask<IReadOnlyList<RagCollectionRecord>> ListCollectionsAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT data FROM lari_rag_collections WHERE tenant_id = @tenant ORDER BY name COLLATE \"C\", collection_id", connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        var result = new List<RagCollectionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(Deserialize<RagCollectionRecord>(reader.GetString(0)));
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>An <c>INSERT ... ON CONFLICT (collection_id) DO UPDATE</c> that only applies when the stored row has the same tenant. The name is unique per tenant, so a different id with the same name makes the database error propagate.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="collection"/> is <c>null</c>.</exception>
    /// <exception cref="UnauthorizedAccessException">A collection with the same id belongs to another tenant.</exception>
    public async ValueTask UpsertCollectionAsync(
        RagCollectionRecord collection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(collection);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_rag_collections (collection_id, tenant_id, name, updated_at, data)
            VALUES (@id, @tenant, @name, @updated, @data)
            ON CONFLICT (collection_id) DO UPDATE
            SET name = EXCLUDED.name, updated_at = EXCLUDED.updated_at, data = EXCLUDED.data
            WHERE lari_rag_collections.tenant_id = EXCLUDED.tenant_id
            """,
            connection);
        command.Parameters.AddWithValue("id", collection.Id);
        command.Parameters.AddWithValue("tenant", collection.TenantId);
        command.Parameters.AddWithValue("name", collection.Name);
        command.Parameters.Add(PostgresSql.Timestamp("updated", collection.UpdatedAt));
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(collection)));
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            throw new UnauthorizedAccessException("The collection belongs to another tenant and cannot be overwritten.");
        }
    }

    /// <inheritdoc />
    /// <remarks>One transaction deletes the documents of the collection first and then the collection itself.</remarks>
    public async ValueTask<bool> DeleteCollectionAsync(
        Guid id, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // Documents first, then the collection (the MongoDB order), now in one transaction.
        await using (var documents = new NpgsqlCommand(
            "DELETE FROM lari_rag_documents WHERE collection_id = @id AND tenant_id = @tenant", connection, transaction))
        {
            documents.Parameters.AddWithValue("id", id);
            documents.Parameters.AddWithValue("tenant", tenantId);
            await documents.ExecuteNonQueryAsync(cancellationToken);
        }

        int deleted;
        await using (var collection = new NpgsqlCommand(
            "DELETE FROM lari_rag_collections WHERE collection_id = @id AND tenant_id = @tenant", connection, transaction))
        {
            collection.Parameters.AddWithValue("id", id);
            collection.Parameters.AddWithValue("tenant", tenantId);
            deleted = await collection.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return deleted > 0;
    }

    /// <inheritdoc />
    /// <remarks>The claim columns and the progress counter are overlaid on the stored record.</remarks>
    public async ValueTask<RagDocumentRecord?> GetDocumentAsync(
        Guid id, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {DocumentColumns} FROM lari_rag_documents WHERE document_id = @id AND tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", tenantId);
        var documents = await ReadDocumentsAsync(command, cancellationToken);
        return documents.Count == 0 ? null : documents[0];
    }

    /// <inheritdoc />
    /// <remarks>Most recently updated first, then by id.</remarks>
    public async ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsAsync(
        Guid collectionId, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {DocumentColumns} FROM lari_rag_documents WHERE collection_id = @collection AND tenant_id = @tenant ORDER BY updated_at DESC, document_id",
            connection);
        command.Parameters.AddWithValue("collection", collectionId);
        command.Parameters.AddWithValue("tenant", tenantId);
        return await ReadDocumentsAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>The text of the document and of the version it replaces is emptied by the database, so it is not sent.</remarks>
    public async ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentSummariesAsync(
        Guid collectionId, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(SummaryListSql, connection);
        command.Parameters.AddWithValue("collection", collectionId);
        command.Parameters.AddWithValue("tenant", tenantId);
        return await ReadDocumentsAsync(command, cancellationToken);
    }

    internal const string SummaryListSql = """
        SELECT CASE WHEN jsonb_typeof(data->'PreviousVersion') = 'object'
                    THEN jsonb_set(jsonb_set(data, '{Content}', '""'), '{PreviousVersion,Content}', '""')
                    ELSE jsonb_set(data, '{Content}', '""') END AS data,
               claimed_by, claim_expires_at, chunks_done
        FROM lari_rag_documents
        WHERE collection_id = @collection AND tenant_id = @tenant
        ORDER BY updated_at DESC, document_id
        """;

    /// <inheritdoc />
    /// <remarks>An <c>INSERT ... ON CONFLICT (document_id) DO UPDATE</c> that only applies when the stored row has the same tenant. A second document with the same content hash in the same collection is refused by a unique index.</remarks>
    /// <exception cref="ArgumentNullException"><paramref name="document"/> is <c>null</c>.</exception>
    /// <exception cref="UnauthorizedAccessException">A document with the same id belongs to another tenant.</exception>
    /// <exception cref="RagDuplicateDocumentException">Another document of the collection already has the same content hash.</exception>
    public async ValueTask UpsertDocumentAsync(
        RagDocumentRecord document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO lari_rag_documents
                (document_id, tenant_id, collection_id, status, updated_at, attempt, next_attempt_at, claimed_by, claim_expires_at, chunks_done, content_hash, data)
            VALUES (@id, @tenant, @collection, @status, @updated, @attempt, @next, @claimedBy, @claimExpires, @chunksDone, @contentHash, @data)
            ON CONFLICT (document_id) DO UPDATE SET
                collection_id = EXCLUDED.collection_id, status = EXCLUDED.status, updated_at = EXCLUDED.updated_at,
                attempt = EXCLUDED.attempt, next_attempt_at = EXCLUDED.next_attempt_at, claimed_by = EXCLUDED.claimed_by,
                claim_expires_at = EXCLUDED.claim_expires_at, chunks_done = EXCLUDED.chunks_done,
                content_hash = EXCLUDED.content_hash, data = EXCLUDED.data
            WHERE lari_rag_documents.tenant_id = EXCLUDED.tenant_id
            """,
            connection);
        command.Parameters.AddWithValue("id", document.Id);
        command.Parameters.AddWithValue("tenant", document.TenantId);
        command.Parameters.AddWithValue("collection", document.CollectionId);
        command.Parameters.AddWithValue("status", (int)document.Status);
        command.Parameters.Add(PostgresSql.Timestamp("updated", document.UpdatedAt));
        command.Parameters.AddWithValue("attempt", document.Attempt);
        command.Parameters.Add(PostgresSql.Timestamp("next", document.NextAttemptAt));
        command.Parameters.Add(PostgresSql.Param("claimedBy", NpgsqlDbType.Text, document.ClaimedBy));
        command.Parameters.Add(PostgresSql.Timestamp("claimExpires", document.ClaimExpiresAt));
        command.Parameters.AddWithValue("chunksDone", document.ChunksDone);
        command.Parameters.Add(PostgresSql.Param("contentHash", NpgsqlDbType.Text, document.ContentHash));
        command.Parameters.Add(PostgresSql.Jsonb("data", Serialize(document)));
        try
        {
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            {
                throw new UnauthorizedAccessException("The document belongs to another tenant and cannot be overwritten.");
            }
        }
        catch (PostgresException exception)
            when (exception.SqlState == "23505"
                && exception.ConstraintName == ContentHashIndexName
                && document.ContentHash is { } hash)
        {
            // Another writer stored the same content in this collection first: name the document that holds it.
            await using var lookup = new NpgsqlCommand(
                DuplicateContentSql,
                connection);
            lookup.Parameters.AddWithValue("tenant", document.TenantId);
            lookup.Parameters.AddWithValue("collection", document.CollectionId);
            lookup.Parameters.AddWithValue("hash", hash);
            lookup.Parameters.AddWithValue("id", document.Id);
            var other = (await ReadDocumentsAsync(lookup, cancellationToken)).FirstOrDefault();
            if (other is null)
            {
                throw;
            }

            throw new RagDuplicateDocumentException(document.CollectionId, hash, other.Id, other.Title, other.Status);
        }
    }

    internal static string DuplicateContentSql =>
        $"SELECT {DocumentColumns} FROM lari_rag_documents WHERE tenant_id = @tenant AND collection_id = @collection AND content_hash = @hash AND document_id <> @id";

    private const string ContentHashIndexName = "ux_lari_rag_documents_collection_hash";

    /// <inheritdoc />
    public async ValueTask<bool> DeleteDocumentAsync(
        Guid id, string tenantId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "DELETE FROM lari_rag_documents WHERE document_id = @id AND tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", tenantId);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <inheritdoc />
    /// <remarks>One <c>UPDATE</c> that evaluates every condition: the document is <c>Processing</c>, its next attempt is due and no unexpired claim exists. On success the claim expires at <paramref name="now"/> plus <paramref name="lease"/>.</remarks>
    public async ValueTask<RagDocumentRecord?> TryClaimDocumentAsync(
        Guid id, string tenantId, string claimedBy, DateTimeOffset now, TimeSpan lease,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        // One statement evaluates every condition and writes the claim, so two replicas cannot both win.
        await using var command = new NpgsqlCommand(
            $"""
            UPDATE lari_rag_documents SET claimed_by = @by, claim_expires_at = @expires
            WHERE document_id = @id AND tenant_id = @tenant AND status = @processing
              AND (next_attempt_at IS NULL OR next_attempt_at <= @now)
              AND (claim_expires_at IS NULL OR claim_expires_at <= @now)
            RETURNING {DocumentColumns}
            """,
            connection);
        command.Parameters.AddWithValue("by", claimedBy);
        command.Parameters.Add(PostgresSql.Timestamp("expires", now + lease));
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("processing", (int)RagDocumentStatus.Processing);
        command.Parameters.Add(PostgresSql.Timestamp("now", now));
        var documents = await ReadDocumentsAsync(command, cancellationToken);
        return documents.Count == 0 ? null : documents[0];
    }

    /// <inheritdoc />
    /// <remarks>Grouped by the database by status and by whether the warning is <c>graph_incomplete</c>, across all tenants.</remarks>
    public async ValueTask<IReadOnlyList<RagDocumentCount>> CountDocumentsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT status, (data->>'Warning') = 'graph_incomplete', count(*) FROM lari_rag_documents GROUP BY 1, 2",
            connection);
        var counts = new List<RagDocumentCount>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts.Add(new RagDocumentCount(
                (RagDocumentStatus)reader.GetInt32(0),
                !reader.IsDBNull(1) && reader.GetBoolean(1),
                reader.GetInt64(2)));
        }

        return counts;
    }

    /// <inheritdoc />
    /// <remarks>Oldest update first, then by id; returns an empty list without querying when <paramref name="limit"/> is zero or negative.</remarks>
    public async ValueTask<IReadOnlyList<RagDocumentRecord>> ListDocumentsByStatusAsync(
        string tenantId, RagDocumentStatus status, int limit, CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return [];
        }

        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {DocumentColumns} FROM lari_rag_documents WHERE tenant_id = @tenant AND status = @status ORDER BY updated_at, document_id LIMIT @limit",
            connection);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("status", (int)status);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadDocumentsAsync(command, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>One <c>UPDATE</c> that applies only to a <c>Processing</c> document still claimed by <paramref name="claimedBy"/>; returns <c>false</c> otherwise.</remarks>
    public async ValueTask<bool> RenewClaimAsync(
        Guid id, string tenantId, string claimedBy, DateTimeOffset expiresAt, int chunksDone,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE lari_rag_documents SET claim_expires_at = @expires, chunks_done = @chunksDone
            WHERE document_id = @id AND tenant_id = @tenant AND status = @processing AND claimed_by = @by
            """,
            connection);
        command.Parameters.Add(PostgresSql.Timestamp("expires", expiresAt));
        command.Parameters.AddWithValue("chunksDone", chunksDone);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", tenantId);
        command.Parameters.AddWithValue("processing", (int)RagDocumentStatus.Processing);
        command.Parameters.AddWithValue("by", claimedBy);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static async Task<IReadOnlyList<RagDocumentRecord>> ReadDocumentsAsync(
        NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var result = new List<RagDocumentRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            // The columns changed in place by the claim statements are authoritative over the stored JSON.
            result.Add(Deserialize<RagDocumentRecord>(reader.GetString(0)) with
            {
                ClaimedBy = PostgresSql.ReadNullableString(reader, 1),
                ClaimExpiresAt = PostgresSql.ReadNullableTimestamp(reader, 2),
                ChunksDone = reader.GetInt32(3)
            });
        }

        return result;
    }
}
