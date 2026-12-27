using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Neo4j.Driver;

namespace Lari.AI.Graph.Neo4j.Storage;

// Read-only exploration of the document graph (IGraphExplorer). Every query is a fixed, parameterised statement scoped to the
// tenant on every node it touches, and every list is bounded; nothing here accepts text from a caller as Cypher.
public sealed partial class Neo4jGraphDocumentStore : IGraphExplorer
{
    private const int ExcerptLength = 200;

    /// <inheritdoc/>
    /// <remarks>Runs the count statements and the entity type query (at most 50 types) in one read transaction with a 30 second timeout; <c>Relationships</c> counts the <c>[:MENTIONS]</c> edges between the tenant's chunks and entities.</remarks>
    public async Task<GraphSummary> GetSummaryAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = _driver.AsyncSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            async Task<int> CountAsync(string cypher)
            {
                var cursor = await tx.RunAsync(cypher, new { tenantId });
                var record = await cursor.SingleAsync();
                return record["n"].As<int>();
            }

            // The indexes are on (tenantId, key). Neo4j uses one only when the statement names both properties, so without the
            // IS NOT NULL on the key (which every node has) each count reads every node of the label, of all tenants.
            var entities = await CountAsync(
                "MATCH (e:Entity {tenantId: $tenantId}) WHERE e.normalizedName IS NOT NULL RETURN count(e) AS n");
            var relationships = await CountAsync(
                "MATCH (c:Chunk {tenantId: $tenantId})-[r:MENTIONS]->(:Entity {tenantId: $tenantId}) WHERE c.id IS NOT NULL RETURN count(r) AS n");
            var documents = await CountAsync("MATCH (d:Document {tenantId: $tenantId}) WHERE d.id IS NOT NULL RETURN count(d) AS n");
            var chunks = await CountAsync("MATCH (c:Chunk {tenantId: $tenantId}) WHERE c.id IS NOT NULL RETURN count(c) AS n");

            var typeCursor = await tx.RunAsync(
                """
                MATCH (e:Entity {tenantId: $tenantId})
                WHERE e.normalizedName IS NOT NULL
                RETURN coalesce(e.type, '') AS type, count(e) AS n
                ORDER BY n DESC, type
                LIMIT 50
                """,
                new { tenantId });
            var types = new List<GraphTypeCount>();
            await foreach (var record in typeCursor)
            {
                types.Add(new GraphTypeCount(record["type"].As<string>(), record["n"].As<int>()));
            }

            return new GraphSummary(entities, relationships, documents, chunks, types);
        }, config => config.WithTimeout(ReadTimeout)).WaitAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>The query and the type are trimmed and lower-cased; the query is matched against the lower-cased name and normalized name with <c>CONTAINS</c>. A blank query or type does not filter. Returns an empty list without querying when <paramref name="limit"/> is below 1; a negative <paramref name="offset"/> is treated as 0. Mentions are counted over all collections of the tenant.</remarks>
    public async Task<IReadOnlyList<GraphEntitySummary>> SearchEntitiesAsync(
        string tenantId, string? query, string? type, int limit, int offset = 0, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (limit < 1) return [];
        await using var session = _driver.AsyncSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (e:Entity {tenantId: $tenantId})
                WHERE ($query IS NULL OR toLower(e.name) CONTAINS $query OR toLower(e.normalizedName) CONTAINS $query)
                  AND ($type IS NULL OR toLower(coalesce(e.type, '')) = $type)
                OPTIONAL MATCH (c:Chunk {tenantId: $tenantId})-[:MENTIONS]->(e)
                WITH e, count(c) AS mentions
                RETURN e.id AS id, e.name AS name, coalesce(e.type, '') AS type, e.normalizedName AS normalizedName, mentions
                ORDER BY mentions DESC, e.name, e.id
                SKIP $offset LIMIT $limit
                """,
                new
                {
                    tenantId,
                    query = string.IsNullOrWhiteSpace(query) ? null : query.Trim().ToLowerInvariant(),
                    type = string.IsNullOrWhiteSpace(type) ? null : type.Trim().ToLowerInvariant(),
                    offset = Math.Max(0, offset),
                    limit
                });
            var entities = new List<GraphEntitySummary>();
            await foreach (var record in cursor) entities.Add(ToSummary(record));
            return (IReadOnlyList<GraphEntitySummary>)entities;
        }, config => config.WithTimeout(ReadTimeout)).WaitAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Neighbors and sources are read up to one row past <see cref="GraphEntityDetail.MaxCounted"/> so that <see cref="GraphEntityDetail.Truncated"/>
    /// is set when either list was cut; the totals are capped at that maximum. A negative limit returns an empty list. Source excerpts are
    /// the first 200 characters of the chunk, sources are ordered by document title, chunk index and chunk id.
    /// </remarks>
    public async Task<GraphEntityDetail?> GetEntityAsync(
        string tenantId, string entityId, int neighborLimit, int sourceLimit, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = _driver.AsyncSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            var centerCursor = await tx.RunAsync(
                """
                MATCH (e:Entity {id: $entityId, tenantId: $tenantId})
                OPTIONAL MATCH (c:Chunk {tenantId: $tenantId})-[:MENTIONS]->(e)
                WITH e, count(c) AS mentions
                RETURN e.id AS id, e.name AS name, coalesce(e.type, '') AS type, e.normalizedName AS normalizedName, mentions
                LIMIT 1
                """,
                new { tenantId, entityId });
            var centers = await centerCursor.ToListAsync();
            if (centers.Count == 0) return null;
            var center = ToSummary(centers[0]);

            var neighborCursor = await tx.RunAsync(
                """
                MATCH (e:Entity {id: $entityId, tenantId: $tenantId})<-[:MENTIONS]-(c:Chunk {tenantId: $tenantId})-[:MENTIONS]->(n:Entity {tenantId: $tenantId})
                WHERE n <> e
                WITH n, count(DISTINCT c) AS shared
                OPTIONAL MATCH (m:Chunk {tenantId: $tenantId})-[:MENTIONS]->(n)
                WITH n, shared, count(m) AS mentions
                RETURN n.id AS id, n.name AS name, coalesce(n.type, '') AS type, n.normalizedName AS normalizedName, mentions, shared
                ORDER BY shared DESC, n.name, n.id
                LIMIT 1001
                """,
                new { tenantId, entityId });
            var allNeighbors = new List<GraphNeighbor>();
            await foreach (var record in neighborCursor) allNeighbors.Add(new GraphNeighbor(ToSummary(record), record["shared"].As<int>()));

            var sourceCursor = await tx.RunAsync(
                """
                MATCH (e:Entity {id: $entityId, tenantId: $tenantId})<-[:MENTIONS]-(c:Chunk {tenantId: $tenantId})
                OPTIONAL MATCH (d:Document {tenantId: $tenantId})-[:HAS_CHUNK]->(c)
                RETURN d.id AS documentId, d.title AS documentTitle, c.id AS chunkId, c.chunkIndex AS chunkIndex,
                       substring(coalesce(c.content, ''), 0, $excerpt) AS excerpt
                ORDER BY documentTitle, chunkIndex, chunkId
                LIMIT 1001
                """,
                new { tenantId, entityId, excerpt = ExcerptLength });
            var allSources = new List<GraphEntitySource>();
            await foreach (var record in sourceCursor)
            {
                allSources.Add(new GraphEntitySource(
                    record["documentId"].As<string?>(),
                    record["documentTitle"].As<string?>(),
                    record["chunkId"].As<string>(),
                    record["chunkIndex"].As<int>(),
                    record["excerpt"].As<string>()));
            }

            // The queries read one row more than the cap, which tells "exactly the cap" from "more than the cap".
            var truncated = allNeighbors.Count > GraphEntityDetail.MaxCounted || allSources.Count > GraphEntityDetail.MaxCounted;
            return new GraphEntityDetail(
                center,
                allNeighbors.Take(Math.Max(0, neighborLimit)).ToList(), Math.Min(allNeighbors.Count, GraphEntityDetail.MaxCounted),
                allSources.Take(Math.Max(0, sourceLimit)).ToList(), Math.Min(allSources.Count, GraphEntityDetail.MaxCounted))
            {
                Truncated = truncated
            };
        }, config => config.WithTimeout(ReadTimeout)).WaitAsync(cancellationToken);
    }

    /// <summary>
    /// One lookup of the given documents by id (the page of the catalog the Graph tab shows), instead of paging through the whole
    /// collection and recomputing its totals on every page.
    /// </summary>
    internal const string DocumentCountsCypher =
        """
        MATCH (d:Document {tenantId: $tenantId, collectionId: $collectionId})
        WHERE d.id IN $documentIds
        OPTIONAL MATCH (d)-[:HAS_CHUNK]->(c:Chunk {tenantId: $tenantId})
        OPTIONAL MATCH (c)-[:MENTIONS]->(e:Entity {tenantId: $tenantId})
        WITH d, count(DISTINCT c) AS chunks, count(DISTINCT e) AS entities
        RETURN d.id AS id, chunks, entities
        ORDER BY id
        """;

    // A read can be the first thing a restarted host does against a graph that was written before the indexes existed: create them
    // here too, and never fail a read because the account cannot (the query then simply runs without them).
    private async Task EnsureIndexesForReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await EnsureSchemaAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Not cached as ready: the next call retries.
        }
    }

    /// <inheritdoc/>
    /// <remarks>Answers with one indexed query (see <c>DocumentCountsCypher</c>) instead of paging the collection. Returns an empty list without querying when <paramref name="documentIds"/> is empty. Documents that are not in the collection are left out; the rows are ordered by the document id as text. The graph indexes are created first on a best-effort basis (a failure to create them does not fail the read).</remarks>
    public async Task<IReadOnlyList<GraphCollectionDocument>> GetDocumentCountsAsync(
        string tenantId, Guid collectionId, IReadOnlyList<Guid> documentIds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (documentIds.Count == 0) return [];
        await EnsureIndexesForReadAsync(cancellationToken);
        var ids = documentIds.Select(id => id.ToString()).ToArray();
        await using var session = _driver.AsyncSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(DocumentCountsCypher, new { tenantId, collectionId = collectionId.ToString(), documentIds = ids });
            var found = new List<GraphCollectionDocument>();
            await foreach (var record in cursor)
            {
                if (Guid.TryParse(record["id"].As<string>(), out var id))
                {
                    found.Add(new GraphCollectionDocument(id, record["chunks"].As<int>(), record["entities"].As<int>()));
                }
            }

            return (IReadOnlyList<GraphCollectionDocument>)found;
        }, config => config.WithTimeout(ReadTimeout)).WaitAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>The documents are ordered by their id as text; a negative <paramref name="documentOffset"/> or <paramref name="documentLimit"/> is treated as 0. The collection-wide counts are computed on every call. The graph indexes are created first on a best-effort basis.</remarks>
    public async Task<GraphCollectionView> GetCollectionGraphAsync(
        string tenantId, Guid collectionId, int documentOffset, int documentLimit, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureIndexesForReadAsync(cancellationToken);
        var collection = collectionId.ToString();
        await using var session = _driver.AsyncSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            var documents = await SingleCountAsync(tx,
                "MATCH (d:Document {tenantId: $tenantId, collectionId: $collectionId}) RETURN count(d) AS n",
                new { tenantId, collectionId = collection });
            var chunks = await SingleCountAsync(tx,
                "MATCH (c:Chunk {tenantId: $tenantId, collectionId: $collectionId}) RETURN count(c) AS n",
                new { tenantId, collectionId = collection });

            var totalsCursor = await tx.RunAsync(
                """
                MATCH (:Chunk {tenantId: $tenantId, collectionId: $collectionId})-[r:MENTIONS]->(e:Entity {tenantId: $tenantId})
                RETURN count(r) AS relationships, count(DISTINCT e) AS entities
                """,
                new { tenantId, collectionId = collection });
            var totals = await totalsCursor.SingleAsync();

            var pageCursor = await tx.RunAsync(
                """
                MATCH (d:Document {tenantId: $tenantId, collectionId: $collectionId})
                WITH d ORDER BY d.id SKIP $offset LIMIT $limit
                OPTIONAL MATCH (d)-[:HAS_CHUNK]->(c:Chunk {tenantId: $tenantId})
                OPTIONAL MATCH (c)-[:MENTIONS]->(e:Entity {tenantId: $tenantId})
                WITH d, count(DISTINCT c) AS chunks, count(DISTINCT e) AS entities
                RETURN d.id AS id, chunks, entities
                ORDER BY id
                """,
                new { tenantId, collectionId = collection, offset = Math.Max(0, documentOffset), limit = Math.Max(0, documentLimit) });
            var page = new List<GraphCollectionDocument>();
            await foreach (var record in pageCursor)
            {
                if (Guid.TryParse(record["id"].As<string>(), out var id))
                {
                    page.Add(new GraphCollectionDocument(id, record["chunks"].As<int>(), record["entities"].As<int>()));
                }
            }

            return new GraphCollectionView(totals["entities"].As<int>(), totals["relationships"].As<int>(), documents, chunks, page);
        }, config => config.WithTimeout(ReadTimeout)).WaitAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>The chunk list is bounded by <see cref="GraphDocumentView.MaxChunks"/>. No entity is read when <paramref name="entityLimit"/> is 0 or less. The collection id of the view is <see langword="null"/> when the document node has none or it is not a GUID. The graph indexes are created first on a best-effort basis.</remarks>
    public async Task<GraphDocumentView?> GetDocumentGraphAsync(
        string tenantId, Guid documentId, int entityLimit, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureIndexesForReadAsync(cancellationToken);
        var document = documentId.ToString();
        await using var session = _driver.AsyncSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            var headCursor = await tx.RunAsync(
                "MATCH (d:Document {id: $documentId, tenantId: $tenantId}) RETURN d.collectionId AS collectionId LIMIT 1",
                new { tenantId, documentId = document });
            var heads = await headCursor.ToListAsync();
            if (heads.Count == 0) return null;
            Guid? collectionId = Guid.TryParse(heads[0]["collectionId"].As<string?>(), out var parsed) ? parsed : null;

            var chunkCursor = await tx.RunAsync(
                """
                MATCH (:Document {id: $documentId, tenantId: $tenantId})-[:HAS_CHUNK]->(c:Chunk {tenantId: $tenantId})
                OPTIONAL MATCH (c)-[:MENTIONS]->(e:Entity {tenantId: $tenantId})
                RETURN c.chunkIndex AS chunkIndex, count(DISTINCT e) AS entities
                ORDER BY chunkIndex
                LIMIT $maxChunks
                """,
                new { tenantId, documentId = document, maxChunks = GraphDocumentView.MaxChunks });
            var chunks = new List<GraphChunkEntityCount>();
            await foreach (var record in chunkCursor)
            {
                chunks.Add(new GraphChunkEntityCount(record["chunkIndex"].As<int>(), record["entities"].As<int>()));
            }

            var entities = new List<GraphEntitySummary>();
            if (entityLimit > 0)
            {
                var entityCursor = await tx.RunAsync(
                    """
                    MATCH (:Document {id: $documentId, tenantId: $tenantId})-[:HAS_CHUNK]->(c:Chunk {tenantId: $tenantId})-[:MENTIONS]->(e:Entity {tenantId: $tenantId})
                    WITH e, count(DISTINCT c) AS mentions
                    RETURN e.id AS id, e.name AS name, coalesce(e.type, '') AS type, e.normalizedName AS normalizedName, mentions
                    ORDER BY mentions DESC, e.name, e.id
                    LIMIT $limit
                    """,
                    new { tenantId, documentId = document, limit = entityLimit });
                await foreach (var record in entityCursor) entities.Add(ToSummary(record));
            }

            return new GraphDocumentView(documentId, collectionId, chunks, entities);
        }, config => config.WithTimeout(ReadTimeout)).WaitAsync(cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>The entities are bounded by <see cref="GraphChunkView.MaxEntities"/>, most mentioned first; related chunks are read only when <paramref name="neighborLimit"/> is above 0, and excerpts are the first 200 characters.</remarks>
    public async Task<GraphChunkView?> GetChunkAsync(
        string tenantId, string chunkId, int neighborLimit, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var session = _driver.AsyncSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            var headCursor = await tx.RunAsync(
                """
                MATCH (c:Chunk {id: $chunkId, tenantId: $tenantId})
                OPTIONAL MATCH (d:Document {tenantId: $tenantId})-[:HAS_CHUNK]->(c)
                RETURN c.id AS id, c.chunkIndex AS chunkIndex, coalesce(c.content, '') AS content, d.id AS documentId
                LIMIT 1
                """,
                new { tenantId, chunkId });
            var heads = await headCursor.ToListAsync();
            if (heads.Count == 0) return null;
            var head = heads[0];

            var entityCursor = await tx.RunAsync(
                """
                MATCH (:Chunk {id: $chunkId, tenantId: $tenantId})-[:MENTIONS]->(e:Entity {tenantId: $tenantId})
                OPTIONAL MATCH (m:Chunk {tenantId: $tenantId})-[:MENTIONS]->(e)
                WITH e, count(m) AS mentions
                RETURN e.id AS id, e.name AS name, coalesce(e.type, '') AS type, e.normalizedName AS normalizedName, mentions
                ORDER BY mentions DESC, e.name, e.id
                LIMIT $limit
                """,
                new { tenantId, chunkId, limit = GraphChunkView.MaxEntities });
            var entities = new List<GraphEntitySummary>();
            await foreach (var record in entityCursor) entities.Add(ToSummary(record));

            var related = new List<GraphRelatedChunk>();
            if (neighborLimit > 0)
            {
                var relatedCursor = await tx.RunAsync(
                    """
                    MATCH (c:Chunk {id: $chunkId, tenantId: $tenantId})-[:MENTIONS]->(e:Entity {tenantId: $tenantId})<-[:MENTIONS]-(o:Chunk {tenantId: $tenantId})
                    WHERE o <> c
                    WITH o, count(DISTINCT e) AS shared
                    OPTIONAL MATCH (d:Document {tenantId: $tenantId})-[:HAS_CHUNK]->(o)
                    RETURN o.id AS id, o.chunkIndex AS chunkIndex, d.id AS documentId,
                           substring(coalesce(o.content, ''), 0, $excerpt) AS excerpt, shared
                    ORDER BY shared DESC, documentId, chunkIndex, id
                    LIMIT $limit
                    """,
                    new { tenantId, chunkId, excerpt = ExcerptLength, limit = neighborLimit });
                await foreach (var record in relatedCursor)
                {
                    related.Add(new GraphRelatedChunk(
                        record["id"].As<string>(), record["chunkIndex"].As<int>(), ToGuid(record["documentId"].As<string?>()),
                        record["excerpt"].As<string>(), record["shared"].As<int>()));
                }
            }

            return new GraphChunkView(
                head["id"].As<string>(), head["chunkIndex"].As<int>(), ToGuid(head["documentId"].As<string?>()),
                head["content"].As<string>(), entities, related);
        }, config => config.WithTimeout(ReadTimeout)).WaitAsync(cancellationToken);
    }

    private static async Task<int> SingleCountAsync(IAsyncQueryRunner tx, string cypher, object parameters)
    {
        var cursor = await tx.RunAsync(cypher, parameters);
        var record = await cursor.SingleAsync();
        return record["n"].As<int>();
    }

    private static Guid? ToGuid(string? value) => Guid.TryParse(value, out var parsed) ? parsed : null;

    private static GraphEntitySummary ToSummary(IRecord record) => new(
        record["id"].As<string>(),
        record["name"].As<string>(),
        record["type"].As<string>(),
        record["normalizedName"].As<string>(),
        record["mentions"].As<int>());
}
