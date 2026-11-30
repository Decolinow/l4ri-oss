using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Neo4j.Driver;

namespace Lari.AI.Graph.Neo4j.Storage;

/// <summary>
/// RAG document graph. Each document becomes
/// a <c>:Document</c> node with one <c>:Chunk</c> node per chunk, linked by
/// <c>[:HAS_CHUNK]</c>; consecutive chunks are linked with <c>[:NEXT_CHUNK]</c>
/// and consecutive chunks sharing a <c>sectionPath</c> with <c>[:SAME_SECTION]</c>
/// (an O(n) chain, same shape the memory tier uses for <c>[:SAME_SESSION]</c>).
/// Extracted entities are <c>MERGE</c>d into shared <c>:Entity</c> nodes keyed
/// by <c>(tenantId, normalizedName)</c> and linked with <c>[:MENTIONS]</c>. The
/// entity is one node per tenant, shared by every collection (a chunk carries its
/// collection id, so retrieval filters by collection while the explorer lists one
/// row per entity). A uniqueness constraint on that key is created before the first
/// write: without it, <c>MERGE</c> is not atomic across concurrent transactions and
/// parallel ingestion of several collections creates duplicate nodes.
/// Chunks are keyed by a deterministic <c>(documentId, chunkIndex)</c> id so
/// re-indexing overwrites in place instead of orphaning the previous run.
/// </summary>
public sealed partial class Neo4jGraphDocumentStore : IGraphDocumentStore
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);

    internal const string EntityConstraintCypher =
        "CREATE CONSTRAINT lari_entity_identity IF NOT EXISTS FOR (e:Entity) REQUIRE (e.tenantId, e.normalizedName) IS UNIQUE";

    /// <summary>
    /// Range indexes for the lookups the explorer and the ingestion MERGE statements make. Without them every
    /// <c>MATCH (d:Document {tenantId, collectionId})</c>, <c>MATCH (c:Chunk {tenantId, collectionId})</c> and
    /// <c>MERGE (d:Document {id, tenantId})</c> is a scan of every node with the label (all tenants, all collections): on a database
    /// whose page cache is cold that reads the whole label from disk, which made the first load of a collection's Graph tab take
    /// seconds while the repeat loads, served from memory, took milliseconds.
    /// </summary>
    internal static readonly string[] IndexCypher =
    [
        "CREATE INDEX lari_document_collection IF NOT EXISTS FOR (d:Document) ON (d.tenantId, d.collectionId)",
        "CREATE INDEX lari_document_identity IF NOT EXISTS FOR (d:Document) ON (d.tenantId, d.id)",
        "CREATE INDEX lari_chunk_collection IF NOT EXISTS FOR (c:Chunk) ON (c.tenantId, c.collectionId)",
        "CREATE INDEX lari_chunk_identity IF NOT EXISTS FOR (c:Chunk) ON (c.tenantId, c.id)",
    ];

    private readonly IDriver _driver;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private volatile bool _schemaReady;

    /// <inheritdoc/>
    /// <remarks>Always <see cref="ModuleCategory.GraphStorage"/>.</remarks>
    public ModuleCategory? RequiredCategory => ModuleCategory.GraphStorage;

    /// <summary>Creates the store over an existing driver; the store never disposes it. The constraint and indexes are created lazily, on the first write or explorer read that needs them, not here.</summary>
    /// <param name="driver">Driver of the Neo4j cluster the store reads and writes.</param>
    public Neo4jGraphDocumentStore(IDriver driver)
    {
        _driver = driver;
    }

    // Idempotent (IF NOT EXISTS) and run once per store; a failure is not cached, so the next write retries it.
    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaReady) return;
        await _schemaLock.WaitAsync(cancellationToken);
        try
        {
            if (_schemaReady) return;
            await using var session = _driver.AsyncSession();
            await RunSchemaStatementAsync(session, EntityConstraintCypher, cancellationToken);
            foreach (var index in IndexCypher)
            {
                await RunSchemaStatementAsync(session, index, cancellationToken);
            }

            _schemaReady = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    // Two stores (or two replicas) creating the same index at the same moment can deadlock on the schema lock; Neo4j reports that as a
    // transient error and the statement is safe to run again (IF NOT EXISTS), so it is retried a few times.
    private static async Task RunSchemaStatementAsync(IAsyncSession session, string cypher, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var cursor = await session.RunAsync(cypher);
                await cursor.ConsumeAsync();
                return;
            }
            catch (TransientException) when (attempt < 6)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken);
            }
            catch (ClientException exception) when (exception.Code is not null && exception.Code.EndsWith("AlreadyExists", StringComparison.Ordinal))
            {
                // IF NOT EXISTS is checked before the schema write, so a second session creating the same index in between still
                // reports "an equivalent index already exists". The schema is what was asked for, so that is success.
                return;
            }
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Ensures the schema first (the entity uniqueness constraint and the range indexes; a failure is not cached, so the next write retries).
    /// The document is then written in one transaction: chunks of the document that are no longer in <paramref name="document"/> are
    /// deleted, the document, its chunks and entities are merged, the <c>[:NEXT_CHUNK]</c> and <c>[:SAME_SECTION]</c> chains are rebuilt, and
    /// the tenant's entities that no chunk mentions any more are deleted. Writing the same document again overwrites it in place.
    /// </remarks>
    public async Task IndexDocumentAsync(
        GraphDocument document,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureSchemaAsync(cancellationToken);
        var documentId = document.Id.ToString();
        var collectionId = document.CollectionId?.ToString();
        var chunkIds = document.Chunks.Select(chunk => chunk.Id).ToArray();
        var chunks = document.Chunks
            .OrderBy(chunk => chunk.ChunkIndex)
            .Select(chunk => new
            {
                id = chunk.Id,
                tenantId = document.TenantId,
                chunkIndex = chunk.ChunkIndex,
                content = chunk.Content,
                sectionPath = chunk.SectionPath,
                blockType = chunk.BlockType,
                entities = chunk.Entities
                    ?.Select(entity => new
                    {
                        id = entity.Id,
                        name = entity.Name,
                        type = entity.Type,
                        normalizedName = entity.NormalizedName
                    })
                    .ToArray()
            })
            .ToArray();

        await using var session = _driver.AsyncSession();
        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync(
                """
                MATCH (d:Document {id: $documentId, tenantId: $tenantId})-[:HAS_CHUNK]->(c:Chunk)
                WHERE NOT c.id IN $chunkIds
                DETACH DELETE c
                """,
                new { documentId, tenantId = document.TenantId, chunkIds });

            await tx.RunAsync(
                """
                MERGE (d:Document {id: $documentId, tenantId: $tenantId})
                SET d.title = $title, d.fileName = $fileName, d.collectionId = $collectionId
                WITH d
                UNWIND $chunks AS chunk
                MERGE (c:Chunk {id: chunk.id, tenantId: chunk.tenantId})
                SET c.chunkIndex = chunk.chunkIndex,
                    c.content = chunk.content,
                    c.sectionPath = chunk.sectionPath,
                    c.blockType = chunk.blockType,
                    c.collectionId = $collectionId
                MERGE (d)-[:HAS_CHUNK]->(c)
                FOREACH (entity IN coalesce(chunk.entities, []) |
                    MERGE (e:Entity {tenantId: chunk.tenantId, normalizedName: entity.normalizedName})
                    SET e.id = entity.id,
                        e.name = entity.name,
                        e.type = entity.type
                    MERGE (c)-[:MENTIONS]->(e)
                )
                """,
                new
                {
                    documentId,
                    tenantId = document.TenantId,
                    title = document.Title,
                    fileName = document.FileName,
                    collectionId,
                    chunks
                });

            await tx.RunAsync(
                """
                MATCH (d:Document {id: $documentId, tenantId: $tenantId})-[:HAS_CHUNK]->(c:Chunk)
                WITH c
                ORDER BY c.chunkIndex
                WITH collect(c) AS ordered
                UNWIND range(0, size(ordered) - 2) AS i
                WITH ordered[i] AS current, ordered[i + 1] AS next
                MERGE (current)-[:NEXT_CHUNK]->(next)
                """,
                new { documentId, tenantId = document.TenantId });

            await tx.RunAsync(
                """
                MATCH (d:Document {id: $documentId, tenantId: $tenantId})-[:HAS_CHUNK]->(c:Chunk)
                WHERE c.sectionPath IS NOT NULL
                WITH c
                ORDER BY c.chunkIndex
                WITH collect(c) AS ordered
                UNWIND range(0, size(ordered) - 2) AS i
                WITH ordered[i] AS current, ordered[i + 1] AS next
                WHERE current.sectionPath = next.sectionPath
                MERGE (current)-[:SAME_SECTION]-(next)
                """,
                new { documentId, tenantId = document.TenantId });

            // Entity nodes are a shared, tenant-scoped dictionary: a re-index
            // that drops an entity must prune it when no other document in the
            // tenant still mentions it.
            await tx.RunAsync(
                """
                MATCH (e:Entity {tenantId: $tenantId})
                WHERE NOT (e)<-[:MENTIONS]-()
                DETACH DELETE e
                """,
                new { tenantId = document.TenantId });

            return true;
        });
    }

    /// <inheritdoc/>
    /// <remarks>Deletes the <c>:Document</c> node and its <c>:Chunk</c> nodes, then the tenant's entities left without a mention, in one write transaction. Nodes of the keyword index (<c>:KeywordChunk</c>) and the query log are not touched.</remarks>
    public async Task DeleteDocumentAsync(
        string tenantId,
        Guid documentId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = _driver.AsyncSession();
        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync(
                """
                MATCH (d:Document {id: $documentId, tenantId: $tenantId})
                OPTIONAL MATCH (d)-[:HAS_CHUNK]->(c:Chunk)
                DETACH DELETE d, c
                """,
                new { documentId = documentId.ToString(), tenantId });

            // Entity nodes are a shared, tenant-scoped dictionary: removing a
            // document must not touch entities still mentioned by other
            // documents, but orphans (no remaining [:MENTIONS]) can go.
            await tx.RunAsync(
                """
                MATCH (e:Entity {tenantId: $tenantId})
                WHERE NOT (e)<-[:MENTIONS]-()
                DETACH DELETE e
                """,
                new { tenantId });
            return true;
        });
    }

    /// <inheritdoc/>
    /// <remarks>A blank query returns an empty list. The match is a case-sensitive substring test (<c>CONTAINS</c>) of the whole query on the chunk content, the result is not ranked and is cut at <paramref name="limit"/> in the order the database returns it; the read has a 30 second timeout. Chunk entities are not loaded (use <see cref="GetChunkEntitiesAsync"/>).</remarks>
    public async Task<IReadOnlyList<GraphChunk>> SearchAsync(
        string tenantId,
        string query,
        int limit = 10,
        Guid? collectionId = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        await using var session = _driver.AsyncSession();
        var result = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (c:Chunk {tenantId: $tenantId})
                WHERE c.content CONTAINS $query
                  AND ($collectionId IS NULL OR c.collectionId = $collectionId)
                OPTIONAL MATCH (d:Document {tenantId: $tenantId})-[:HAS_CHUNK]->(c)
                RETURN c.id AS id,
                       d.id AS documentId,
                       d.title AS documentTitle,
                       c.chunkIndex AS chunkIndex,
                       c.content AS content,
                       c.sectionPath AS sectionPath,
                       c.blockType AS blockType
                LIMIT $limit
                """,
                new { tenantId, query, limit, collectionId = collectionId?.ToString() });

            var chunks = new List<GraphChunk>();
            await foreach (var record in cursor)
            {
                chunks.Add(new GraphChunk(
                    record["id"].As<string>(),
                    record["chunkIndex"].As<int>(),
                    record["content"].As<string>(),
                    record["sectionPath"].As<string?>(),
                    record["blockType"].As<string?>(),
                    null,
                    record["documentId"].As<string?>(),
                    record["documentTitle"].As<string?>()));
            }
            return chunks;
        }, config => config.WithTimeout(ReadTimeout)).WaitAsync(cancellationToken);

        return result;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<GraphEntity>> GetChunkEntitiesAsync(
        string tenantId,
        string chunkId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = _driver.AsyncSession();
        var result = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (c:Chunk {id: $chunkId, tenantId: $tenantId})-[:MENTIONS]->(e:Entity {tenantId: $tenantId})
                RETURN e.id AS id,
                       e.name AS name,
                       e.type AS type,
                       e.normalizedName AS normalizedName
                """,
                new { chunkId, tenantId });

            var entities = new List<GraphEntity>();
            await foreach (var record in cursor)
            {
                entities.Add(new GraphEntity(
                    record["id"].As<string>(),
                    record["name"].As<string>(),
                    record["type"].As<string>(),
                    record["normalizedName"].As<string>()));
            }
            return entities;
        }, config => config.WithTimeout(ReadTimeout)).WaitAsync(cancellationToken);

        return result;
    }
}
