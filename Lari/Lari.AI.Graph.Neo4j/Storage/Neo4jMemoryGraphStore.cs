using Lari.AI.Core.Memory.Ports;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Memory.Graph;
using Neo4j.Driver;

namespace Lari.AI.Graph.Neo4j.Storage;

/// <summary>
/// The memory graph in Neo4j: the write side (<see cref="IMemoryGraphStore"/>) and the record source the explorer reads
/// (<see cref="IMemoryGraphRecordSource"/>). Labels carry an <c>Mg</c> prefix so they never meet the RAG document graph
/// (<c>:Document</c>, <c>:Chunk</c>, <c>:Entity</c>) or the memory tier (<c>:Memory</c>). Every node and relationship holds
/// <c>tenantId</c> and <c>userId</c>, every query is bound to both, and the uniqueness constraints include them, so two users (or
/// tenants) never share a node. The graph shape is stored as nodes and relationships (<c>:MgMemory</c>, <c>:MgEntity</c>,
/// <c>[:MG_MENTIONS]</c>, <c>[:MG_REL]</c>) so an operator can explore it, and the derived records are also kept as one JSON property
/// of the memory node, which is what the explorer loads in one indexed read. Deleting a memory deletes both.
/// </summary>
public sealed class Neo4jMemoryGraphStore(IDriver driver) : IMemoryGraphStore, IMemoryGraphRecordSource, IDurableMemoryComponent
{
    /// <inheritdoc/>
    public string DurableComponentName => "Neo4j memory graph";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly string[] SchemaStatements =
    [
        "CREATE CONSTRAINT mg_memory_key IF NOT EXISTS FOR (m:MgMemory) REQUIRE (m.tenantId, m.userId, m.id) IS UNIQUE",
        "CREATE CONSTRAINT mg_entity_key IF NOT EXISTS FOR (e:MgEntity) REQUIRE (e.tenantId, e.userId, e.id) IS UNIQUE",
        "CREATE INDEX mg_memory_user IF NOT EXISTS FOR (m:MgMemory) ON (m.tenantId, m.userId)",
        "CREATE INDEX mg_entity_user IF NOT EXISTS FOR (e:MgEntity) ON (e.tenantId, e.userId)"
    ];

    private const int DeleteBatch = 1_000;

    // A transaction that runs longer is ended by the server, so a stuck query cannot hold a request for ever.
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);

    private static Task<T> ReadAsync<T>(IAsyncSession session, Func<IAsyncQueryRunner, Task<T>> work, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return session.ExecuteReadAsync(work, config => config.WithTimeout(QueryTimeout));
    }

    private static Task<T> WriteAsync<T>(IAsyncSession session, Func<IAsyncQueryRunner, Task<T>> work, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return session.ExecuteWriteAsync(work, config => config.WithTimeout(QueryTimeout));
    }

    private readonly SemaphoreSlim _schemaGate = new(1, 1);
    private volatile bool _schemaReady;

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaReady)
        {
            return;
        }

        await _schemaGate.WaitAsync(cancellationToken);
        try
        {
            if (_schemaReady)
            {
                return;
            }

            await using var session = driver.AsyncSession();
            foreach (var statement in SchemaStatements)
            {
                var cursor = await session.RunAsync(statement);
                await cursor.ConsumeAsync();
            }

            _schemaReady = true;
        }
        finally
        {
            _schemaGate.Release();
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Ensures the schema first (two uniqueness constraints and two indexes on tenant and user). In one write transaction it removes the
    /// memory's previous mention and relation edges, upserts the <c>:MgMemory</c> node together with the serialized derived records, merges
    /// the entities (the latest extraction sets their name, type and canonical key) and their mentions, creates the relation edges
    /// (a relation whose source is <see cref="MemoryGraphVocabulary.UserSubject"/> starts at the memory node, any other between two entities;
    /// a relation whose entity nodes are missing creates no edge), and deletes the entities left with no mention.
    /// </remarks>
    public async Task ReplaceMemoryGraphAsync(MemoryGraphWrite write, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        var node = write.Memory;
        var derived = JsonSerializer.Serialize(new Derived(write.Entities, write.Relations), Json);
        var entityIds = write.Entities.Select(entity => entity.Id).ToList();
        var relationKeys = write.Relations
            .Select(relation => $"{relation.SourceId}|{relation.Type}|{relation.TargetId}|{relation.Polarity}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var scope = new Dictionary<string, object?> { ["t"] = write.TenantId, ["u"] = write.UserId, ["id"] = node.Id };

        await using var session = driver.AsyncSession();
        await WriteAsync(session, async tx =>
        {
            // The entities this memory mentioned before: they are checked for orphans after the replace.
            var previous = await tx.RunAsync(
                "MATCH (:MgMemory {tenantId: $t, userId: $u, id: $id})-[:MG_MENTIONS]->(e:MgEntity) RETURN e.id AS id", scope);
            var touched = (await previous.ToListAsync(record => record["id"].As<string>())).ToHashSet(StringComparer.Ordinal);
            touched.UnionWith(entityIds);

            await Run(tx, "MATCH (:MgMemory {tenantId: $t, userId: $u, id: $id})-[r:MG_REL]->() DELETE r", scope);
            await Run(tx, "MATCH (:MgMemory {tenantId: $t, userId: $u, id: $id})-[:MG_MENTIONS]->(e:MgEntity)-[r:MG_REL {memoryId: $id}]->() DELETE r", scope);
            await Run(tx, "MATCH (:MgMemory {tenantId: $t, userId: $u, id: $id})-[x:MG_MENTIONS]->() DELETE x", scope);

            await Run(
                tx,
                """
                MERGE (m:MgMemory {tenantId: $t, userId: $u, id: $id})
                SET m.category = $category, m.importance = $importance, m.createdAt = $createdAt,
                    m.agentId = $agentId, m.agentName = $agentName, m.sessionId = $sessionId, m.runId = $runId,
                    m.tags = $tags, m.excerpt = $excerpt, m.contentHash = $contentHash, m.extractionState = $state,
                    m.extractorVersion = $version, m.extractedAt = $extractedAt, m.derived = $derived,
                    m.entityIds = $entityIds, m.relationKeys = $relationKeys
                """,
                new Dictionary<string, object?>(scope)
                {
                    ["category"] = node.Category,
                    ["importance"] = node.Importance,
                    ["createdAt"] = node.CreatedAt.ToUniversalTime().ToString("O"),
                    ["agentId"] = node.AgentId,
                    ["agentName"] = node.AgentName,
                    ["sessionId"] = node.SessionId,
                    ["runId"] = node.RunId,
                    ["tags"] = node.Tags.ToList(),
                    ["excerpt"] = node.Excerpt,
                    ["contentHash"] = node.ContentHash,
                    ["state"] = node.ExtractionState,
                    ["version"] = write.ExtractorVersion,
                    ["extractedAt"] = write.ExtractedAt.ToUniversalTime().ToString("O"),
                    ["derived"] = derived,
                    ["entityIds"] = entityIds,
                    ["relationKeys"] = relationKeys
                });

            if (write.Entities.Count > 0)
            {
                await Run(
                    tx,
                    """
                    MATCH (m:MgMemory {tenantId: $t, userId: $u, id: $id})
                    UNWIND $entities AS ent
                    MERGE (e:MgEntity {tenantId: $t, userId: $u, id: ent.id})
                    SET e.name = ent.name, e.type = ent.type, e.canonicalKey = ent.canonicalKey
                    MERGE (m)-[x:MG_MENTIONS]->(e)
                    SET x.quote = ent.quote, x.start = ent.start, x.end = ent.end, x.confidence = ent.confidence,
                        x.grounding = ent.grounding, x.aliases = ent.aliases
                    """,
                    new Dictionary<string, object?>(scope)
                    {
                        ["entities"] = write.Entities.Select(entity => new Dictionary<string, object?>
                        {
                            ["id"] = entity.Id,
                            ["name"] = entity.Name,
                            ["type"] = entity.Type,
                            ["canonicalKey"] = entity.CanonicalKey,
                            ["quote"] = entity.Evidence.Quote,
                            ["start"] = entity.Evidence.Start,
                            ["end"] = entity.Evidence.End,
                            ["confidence"] = entity.Confidence,
                            ["grounding"] = entity.Evidence.Grounding.ToString().ToLowerInvariant(),
                            ["aliases"] = entity.Aliases.ToList()
                        }).ToList()
                    });
            }

            var userRelations = write.Relations.Where(relation => relation.SourceId == MemoryGraphVocabulary.UserSubject).ToList();
            var entityRelations = write.Relations.Where(relation => relation.SourceId != MemoryGraphVocabulary.UserSubject).ToList();
            if (userRelations.Count > 0)
            {
                await Run(
                    tx,
                    """
                    MATCH (m:MgMemory {tenantId: $t, userId: $u, id: $id})
                    UNWIND $relations AS rel
                    MATCH (target:MgEntity {tenantId: $t, userId: $u, id: rel.targetId})
                    CREATE (m)-[r:MG_REL {id: rel.id, tenantId: $t, userId: $u, memoryId: $id, userSubject: true}]->(target)
                    SET r.type = rel.type, r.polarity = rel.polarity, r.confidence = rel.confidence, r.verified = rel.verified,
                        r.quote = rel.quote, r.start = rel.start, r.end = rel.end, r.grounding = rel.grounding
                    """,
                    new Dictionary<string, object?>(scope) { ["relations"] = RelationMaps(userRelations) });
            }

            if (entityRelations.Count > 0)
            {
                await Run(
                    tx,
                    """
                    UNWIND $relations AS rel
                    MATCH (source:MgEntity {tenantId: $t, userId: $u, id: rel.sourceId})
                    MATCH (target:MgEntity {tenantId: $t, userId: $u, id: rel.targetId})
                    CREATE (source)-[r:MG_REL {id: rel.id, tenantId: $t, userId: $u, memoryId: $id, userSubject: false}]->(target)
                    SET r.type = rel.type, r.polarity = rel.polarity, r.confidence = rel.confidence, r.verified = rel.verified,
                        r.quote = rel.quote, r.start = rel.start, r.end = rel.end, r.grounding = rel.grounding
                    """,
                    new Dictionary<string, object?>(scope) { ["relations"] = RelationMaps(entityRelations) });
            }

            await RemoveOrphansAsync(tx, write.TenantId, write.UserId, touched);
            return true;
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<int> DeleteMemoryAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        var scope = new Dictionary<string, object?> { ["t"] = tenantId, ["u"] = userId, ["id"] = memoryId };
        await using var session = driver.AsyncSession();
        return await WriteAsync(session, async tx =>
        {
            var previous = await tx.RunAsync(
                "MATCH (:MgMemory {tenantId: $t, userId: $u, id: $id})-[:MG_MENTIONS]->(e:MgEntity) RETURN e.id AS id", scope);
            var touched = (await previous.ToListAsync(record => record["id"].As<string>())).ToHashSet(StringComparer.Ordinal);

            await Run(tx, "MATCH (:MgMemory {tenantId: $t, userId: $u, id: $id})-[:MG_MENTIONS]->(:MgEntity)-[r:MG_REL {memoryId: $id}]->() DELETE r", scope);
            var cursor = await tx.RunAsync(
                "MATCH (m:MgMemory {tenantId: $t, userId: $u, id: $id}) DETACH DELETE m RETURN count(m) AS removed", scope);
            var removed = (int)(await cursor.SingleAsync())["removed"].As<long>();
            await RemoveOrphansAsync(tx, tenantId, userId, touched);
            return removed;
        }, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Deletes the user's memory nodes and then the entity nodes, 1,000 per transaction, so a large graph does not need one
    /// transaction the size of the graph. A failure leaves the rest in place and calling again removes it. The returned count is
    /// the number of memory nodes removed.
    /// </remarks>
    public async Task<int> DeleteUserAsync(string tenantId, string userId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        var scope = new Dictionary<string, object?> { ["t"] = tenantId, ["u"] = userId, ["batch"] = DeleteBatch };
        await using var session = driver.AsyncSession();
        var removed = await DeleteInBatchesAsync(
            session,
            "MATCH (m:MgMemory {tenantId: $t, userId: $u}) WITH m LIMIT $batch DETACH DELETE m RETURN count(*) AS removed",
            scope,
            cancellationToken);
        await DeleteInBatchesAsync(
            session,
            "MATCH (e:MgEntity {tenantId: $t, userId: $u}) WITH e LIMIT $batch DETACH DELETE e RETURN count(*) AS removed",
            scope,
            cancellationToken);
        return removed;
    }

    /// <inheritdoc/>
    /// <remarks>Deletes the tenant's memory nodes and then the entity nodes in batches, like <see cref="DeleteUserAsync"/>.</remarks>
    public async Task<int> DeleteTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        var scope = new Dictionary<string, object?> { ["t"] = tenantId, ["batch"] = DeleteBatch };
        await using var session = driver.AsyncSession();
        var removed = await DeleteInBatchesAsync(
            session,
            "MATCH (m:MgMemory {tenantId: $t}) WITH m LIMIT $batch DETACH DELETE m RETURN count(*) AS removed",
            scope,
            cancellationToken);
        await DeleteInBatchesAsync(
            session,
            "MATCH (e:MgEntity {tenantId: $t}) WITH e LIMIT $batch DETACH DELETE e RETURN count(*) AS removed",
            scope,
            cancellationToken);
        return removed;
    }

    // Runs a delete that takes at most $batch nodes until one finds fewer than that. Returns how many it removed.
    private static async Task<int> DeleteInBatchesAsync(
        IAsyncSession session, string cypher, IDictionary<string, object?> parameters, CancellationToken cancellationToken)
    {
        var total = 0L;
        long removed;
        do
        {
            removed = await WriteAsync(session, async tx =>
            {
                var cursor = await tx.RunAsync(cypher, parameters);
                await cursor.FetchAsync();
                return cursor.Current["removed"].As<long>();
            }, cancellationToken);
            total += removed;
        }
        while (removed == DeleteBatch);

        return (int)total;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ListMemoryIdsAsync(
        string tenantId, string userId, int limit, string? after, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var session = driver.AsyncSession();
        return await ReadAsync(session, async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (m:MgMemory {tenantId: $t, userId: $u})
                WHERE $after IS NULL OR m.id > $after
                RETURN m.id AS id ORDER BY id LIMIT $limit
                """,
                new { t = tenantId, u = userId, after, limit });
            return (IReadOnlyList<string>)await cursor.ToListAsync(record => record["id"].As<string>());
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ListUserIdsAsync(string tenantId, int limit, string? after, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var session = driver.AsyncSession();
        return await ReadAsync(session, async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (m:MgMemory {tenantId: $t})
                WHERE $after IS NULL OR m.userId > $after
                RETURN DISTINCT m.userId AS id ORDER BY id LIMIT $limit
                """,
                new { t = tenantId, after, limit });
            return (IReadOnlyList<string>)await cursor.ToListAsync(record => record["id"].As<string>());
        }, cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>Reads the memory nodes ordered by creation time (the stored ISO 8601 text), newest first, and rebuilds each record from the JSON kept on the node.</remarks>
    public async Task<IReadOnlyList<MemoryGraphRecord>> LoadUserAsync(
        string tenantId, string userId, int limit, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var session = driver.AsyncSession();
        var nodes = await ReadAsync(session, async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (m:MgMemory {tenantId: $t, userId: $u})
                RETURN m ORDER BY m.createdAt DESC, m.id LIMIT $limit
                """,
                new { t = tenantId, u = userId, limit });
            return await cursor.ToListAsync(record => record["m"].As<INode>());
        }, cancellationToken);
        return nodes.Select(ToRecord).ToList();
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MemoryGraphEntityName>> ListEntityNamesAsync(
        string tenantId, string userId, int limit, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var session = driver.AsyncSession();
        return await ReadAsync(session, async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (e:MgEntity {tenantId: $t, userId: $u})
                WITH e LIMIT $limit
                OPTIONAL MATCH (:MgMemory)-[x:MG_MENTIONS]->(e)
                RETURN e.id AS id, e.name AS name, collect(x.aliases) AS aliases
                """,
                new { t = tenantId, u = userId, limit });
            return (IReadOnlyList<MemoryGraphEntityName>)await cursor.ToListAsync(record => new MemoryGraphEntityName(
                record["id"].As<string>(),
                record["aliases"].As<List<object>>()
                    .SelectMany(list => list as IEnumerable<object> ?? [])
                    .Select(alias => alias.ToString() ?? string.Empty)
                    .Prepend(record["name"].As<string>())
                    .Distinct(StringComparer.Ordinal)
                    .ToList()));
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MemoryGraphRecord>> LoadByEntitiesAsync(
        string tenantId, string userId, IReadOnlyCollection<string> entityIds, int limit, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var session = driver.AsyncSession();
        var nodes = await ReadAsync(session, async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (e:MgEntity {tenantId: $t, userId: $u})<-[:MG_MENTIONS]-(m:MgMemory)
                WHERE e.id IN $ids
                RETURN DISTINCT m ORDER BY m.createdAt DESC, m.id LIMIT $limit
                """,
                new { t = tenantId, u = userId, ids = entityIds.ToList(), limit });
            return await cursor.ToListAsync(record => record["m"].As<INode>());
        }, cancellationToken);
        return nodes.Select(ToRecord).ToList();
    }

    /// <inheritdoc/>
    public async Task<MemoryGraphRecord?> LoadMemoryAsync(
        string tenantId, string userId, string memoryId, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var session = driver.AsyncSession();
        var nodes = await ReadAsync(session, async tx =>
        {
            var cursor = await tx.RunAsync(
                "MATCH (m:MgMemory {tenantId: $t, userId: $u, id: $id}) RETURN m LIMIT 1",
                new { t = tenantId, u = userId, id = memoryId });
            return await cursor.ToListAsync(record => record["m"].As<INode>());
        }, cancellationToken);
        return nodes.Count == 0 ? null : ToRecord(nodes[0]);
    }

    /// <inheritdoc/>
    /// <remarks>The query is a case-insensitive substring of the user id. The entity and relation counts are the distinct entity ids and relation keys over the user's memory nodes; users are ordered by id.</remarks>
    public async Task<IReadOnlyList<MemoryGraphUserCount>> ListUsersAsync(
        string tenantId, string? query, int limit, int offset, CancellationToken cancellationToken)
    {
        await EnsureSchemaAsync(cancellationToken);
        await using var session = driver.AsyncSession();
        return await ReadAsync(session, async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (m:MgMemory {tenantId: $t})
                WHERE $q IS NULL OR toLower(m.userId) CONTAINS toLower($q)
                WITH DISTINCT m.userId AS userId ORDER BY userId SKIP $offset LIMIT $limit
                MATCH (m:MgMemory {tenantId: $t, userId: userId})
                WITH userId, count(m) AS memories, collect(m.entityIds) AS entityLists, collect(m.relationKeys) AS relationLists
                RETURN userId, memories,
                       size(reduce(acc = [], list IN entityLists | acc + [x IN list WHERE NOT x IN acc])) AS entities,
                       size(reduce(acc = [], list IN relationLists | acc + [x IN list WHERE NOT x IN acc])) AS relations
                ORDER BY userId
                """,
                new { t = tenantId, q = string.IsNullOrWhiteSpace(query) ? null : query.Trim(), offset, limit });
            return (IReadOnlyList<MemoryGraphUserCount>)await cursor.ToListAsync(record => new MemoryGraphUserCount(
                record["userId"].As<string>(),
                (int)record["memories"].As<long>(),
                (int)record["entities"].As<long>(),
                (int)record["relations"].As<long>()));
        }, cancellationToken);
    }

    private static MemoryGraphRecord ToRecord(INode node)
    {
        var derived = JsonSerializer.Deserialize<Derived>(node["derived"].As<string>(), Json) ?? new Derived([], []);
        return new MemoryGraphRecord(
            new MemoryGraphMemoryNode(
                node["id"].As<string>(),
                node["category"].As<string>(),
                (int)node["importance"].As<long>(),
                DateTimeOffset.Parse(node["createdAt"].As<string>(), System.Globalization.CultureInfo.InvariantCulture),
                node.Properties.TryGetValue("agentId", out var agentId) ? agentId as string : null,
                node.Properties.TryGetValue("agentName", out var agentName) ? agentName as string : null,
                node.Properties.TryGetValue("sessionId", out var sessionId) ? sessionId as string : null,
                node.Properties.TryGetValue("runId", out var runId) ? runId as string : null,
                node.Properties.TryGetValue("tags", out var tags) && tags is IEnumerable<object> list ? list.Select(item => item.ToString() ?? string.Empty).ToList() : [],
                node["excerpt"].As<string>(),
                node["contentHash"].As<string>(),
                node["extractionState"].As<string>()),
            node["extractorVersion"].As<string>(),
            DateTimeOffset.Parse(node["extractedAt"].As<string>(), System.Globalization.CultureInfo.InvariantCulture),
            derived.Entities,
            derived.Relations);
    }

    private static List<Dictionary<string, object?>> RelationMaps(IEnumerable<ExtractedRelation> relations)
        => relations.Select(relation => new Dictionary<string, object?>
        {
            ["id"] = relation.Id,
            ["sourceId"] = relation.SourceId,
            ["targetId"] = relation.TargetId,
            ["type"] = relation.Type,
            ["polarity"] = relation.Polarity.ToString().ToLowerInvariant(),
            ["confidence"] = relation.Confidence,
            ["verified"] = relation.Verified,
            ["quote"] = relation.Evidence.Quote,
            ["start"] = relation.Evidence.Start,
            ["end"] = relation.Evidence.End,
            ["grounding"] = relation.Evidence.Grounding.ToString().ToLowerInvariant()
        }).ToList();

    private static async Task RemoveOrphansAsync(IAsyncQueryRunner tx, string tenantId, string userId, IReadOnlyCollection<string> entityIds)
    {
        if (entityIds.Count == 0)
        {
            return;
        }

        // Writing a property first takes the node's lock, so a concurrent save that adds a mention has committed (and is seen by
        // the predicate) or waits for this transaction; without it the node could be found unused and deleted with a new mention.
        await Run(
            tx,
            """
            MATCH (e:MgEntity {tenantId: $t, userId: $u})
            WHERE e.id IN $ids
            SET e.orphanCheck = true
            REMOVE e.orphanCheck
            WITH e
            WHERE NOT ()-[:MG_MENTIONS]->(e)
            DETACH DELETE e
            """,
            new Dictionary<string, object?> { ["t"] = tenantId, ["u"] = userId, ["ids"] = entityIds.ToList() });
    }

    private static async Task Run(IAsyncQueryRunner tx, string cypher, IDictionary<string, object?> parameters)
    {
        var cursor = await tx.RunAsync(cypher, parameters);
        await cursor.ConsumeAsync();
    }

    private sealed record Derived(IReadOnlyList<ExtractedEntity> Entities, IReadOnlyList<ExtractedRelation> Relations);
}
