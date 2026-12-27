using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Neo4j.Driver;

namespace Lari.AI.Graph.Neo4j.Storage;

/// <summary>
/// Graph-backed memory tier — the first
/// implementation of <see cref="ModuleCategory.GraphStorage"/>, proving
/// <c>CompositeMemoryService</c>'s tier-orchestration design
/// actually accepts a third backend with zero orchestrator changes. Each
/// <see cref="UserMemory"/> becomes a <c>:Memory</c> node; memories saved in
/// the same session are linked with a <c>:SAME_SESSION</c> relationship —
/// the graph structure a future traversal-based retrieval strategy (e.g.
/// "memories related to this one") would build on, not exercised by
/// <see cref="SearchAsync"/> today, which uses the same term-coverage
/// scoring as <c>InMemoryFullTextMemoryBackend</c> for consistency across
/// tiers.
///
/// <para>
/// Session structure: one
/// <c>:Session</c> node per session with a <c>[:HAS_MEMORY]</c> edge to
/// each memory saved in it, and <c>[:SAME_SESSION]</c> only between
/// <em>consecutive</em> memories (a chain), not the previous all-to-all
/// clique. This reduces same-session edges from O(n²) to O(n) and enables
/// session-based traversal (<c>MATCH (:Session {id})-[:HAS_MEMORY]->(m)</c>)
/// without walking every pairwise relationship. The node label stays
/// <c>:Memory</c> (not the current capability behavior's illustrative <c>:UserMemory</c>) to
/// avoid a disruptive rename across every query in this class ahead of
/// G1's broader document-graph schema landing; reconcile the label if/when
/// G1 introduces its own node-naming convention.
/// </para>
/// </summary>
public sealed class Neo4jMemoryBackend : IMemoryBackend, IDurableMemoryComponent
{
    /// <inheritdoc/>
    public string DurableComponentName => "Neo4j memory graph tier";

    private readonly IDriver _driver;
    private readonly IGraphStoreResolver? _graphStores;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IDriver, Lazy<Task>> _schema = new();

    /// <inheritdoc/>
    /// <remarks>Always <c>graph</c>.</remarks>
    public string BackendName => "graph";
    /// <inheritdoc/>
    /// <remarks>Always <see cref="ModuleCategory.GraphStorage"/>.</remarks>
    public ModuleCategory? RequiredCategory => ModuleCategory.GraphStorage;

    /// <inheritdoc/>
    public bool SupportsAgentScope => true;

    /// <param name="driver">The host-default cluster, used when no tenant-resolved cluster is available.</param>
    /// <param name="graphStores">
    /// Resolves the cluster of the tenant's active graph storage module (capability <c>memory</c>). With it the tier follows the
    /// tenant binding like the document graph does, instead of always writing to the host default.
    /// </param>
    public Neo4jMemoryBackend(IDriver driver, IGraphStoreResolver? graphStores = null)
    {
        _driver = driver;
        _graphStores = graphStores;
    }

    private const string Capability = "memory";

    /// <summary>The driver of the tenant's cluster, with the memory schema (the constraint and the index) ensured once per driver.</summary>
    private async Task<IDriver> DriverForAsync(string tenantId, CancellationToken cancellationToken)
    {
        var driver = _driver;
        if (_graphStores is not null && !string.IsNullOrWhiteSpace(tenantId))
        {
            var handle = await _graphStores.ResolveAsync(tenantId, Capability, cancellationToken);
            if (handle is Neo4jGraphStoreHandle neo4j)
            {
                driver = neo4j.Driver;
            }
        }

        // Best effort: a cluster that already holds duplicate ids cannot take the constraint, and the tier keeps working without it.
        await _schema.GetValue(driver, d => new Lazy<Task>(() => EnsureSchemaAsync(d))).Value;
        return driver;
    }

    private static async Task EnsureSchemaAsync(IDriver driver)
    {
        try
        {
            await using var session = driver.AsyncSession();
            foreach (var statement in new[]
                     {
                         "CREATE CONSTRAINT memory_tenant_id IF NOT EXISTS FOR (m:Memory) REQUIRE (m.tenantId, m.id) IS UNIQUE",
                         "CREATE INDEX memory_tenant_user IF NOT EXISTS FOR (m:Memory) ON (m.tenantId, m.userId)"
                     })
            {
                var cursor = await session.RunAsync(statement);
                await cursor.ConsumeAsync();
            }
        }
        catch (Exception exception) when (exception is Neo4jException or InvalidOperationException)
        {
            // Left as it is: the next process start tries again.
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Uses the cluster of the tenant when a graph store resolver is available, otherwise the host-default driver. Merges the
    /// <c>:Memory</c> node and its <c>:Session</c> (the creation time is stored in UTC so that the text order is the time order), links the memory to the newest other memory of the session with <c>[:SAME_SESSION]</c>,
    /// and links it to the existing <c>:Chunk</c> nodes named in <see cref="UserMemory.References"/> (ids with no chunk node are skipped).
    /// </remarks>
    /// <exception cref="UnauthorizedAccessException">The memory id already exists in the tenant for a different user.</exception>
    public async Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default)
    {
        await using var session = (await DriverForAsync(memory.TenantId, cancellationToken)).AsyncSession();
        await session.ExecuteWriteAsync(async tx =>
        {
            // A memory id belongs to the tenant and user that first saved it; another owner may not overwrite it.
            var foreign = await tx.RunAsync(
                "MATCH (m:Memory {tenantId: $tenantId, id: $id}) WHERE m.userId <> $userId RETURN count(m) AS foreign",
                new { id = memory.Id, tenantId = memory.TenantId, userId = memory.UserId });
            if ((await foreign.SingleAsync())["foreign"].As<long>() > 0)
            {
                throw new UnauthorizedAccessException("The memory belongs to another owner and cannot be overwritten.");
            }

            await tx.RunAsync(
                """
                MERGE (s:Session {id: $sessionId, tenantId: $tenantId, userId: $userId})
                ON CREATE SET s.startedAt = $createdAt
                MERGE (m:Memory {tenantId: $tenantId, id: $id})
                SET m.content = $content,
                    m.userId = $userId,
                    m.sessionId = $sessionId,
                    m.runId = $runId,
                    m.category = $category,
                    m.importance = $importance,
                    m.reason = $reason,
                    m.createdAt = $createdAt,
                    m.agentScope = $agentScope
                MERGE (s)-[:HAS_MEMORY]->(m)
                WITH s, m
                OPTIONAL MATCH (s)-[:HAS_MEMORY]->(prev:Memory)
                WHERE prev.id <> m.id
                WITH m, prev
                ORDER BY prev.createdAt DESC
                LIMIT 1
                FOREACH (p IN CASE WHEN prev IS NULL THEN [] ELSE [prev] END |
                    MERGE (m)-[:SAME_SESSION]-(p)
                )
                """,
                new
                {
                    id = memory.Id,
                    content = memory.Content,
                    tenantId = memory.TenantId,
                    userId = memory.UserId,
                    sessionId = memory.SessionId,
                    runId = memory.RunId,
                    category = memory.Category,
                    importance = memory.Importance,
                    reason = memory.Reason,
                    createdAt = memory.CreatedAt.ToUniversalTime().ToString("O"),
                    agentScope = memory.AgentScope
                });

            // G11: Create [:REFERENCES] relationships to chunks if memory has references
            if (memory.References is { Count: > 0 })
            {
                await tx.RunAsync(
                    """
                    MATCH (m:Memory {id: $memoryId, tenantId: $tenantId})
                    UNWIND $chunkIds AS chunkId
                    MATCH (c:Chunk {id: chunkId, tenantId: $tenantId})
                    MERGE (m)-[:REFERENCES]->(c)
                    """,
                    new
                    {
                        memoryId = memory.Id,
                        tenantId = memory.TenantId,
                        chunkIds = memory.References
                    });
            }

            return true;
        });
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The candidates are the user's memories (optionally of one session) whose lower-cased content contains at least one whitespace-separated
    /// term of the query (terms of one letter and function words are dropped first), newest first, at most 500. The score is the fraction of terms the content contains. Memories linked to a hit by
    /// <c>[:SAME_SESSION]</c> are added with half of their own score when it is above 0. Every result carries the chunks it references
    /// directly, then those referenced by its same-session neighbours. An empty query returns an empty list; <paramref name="limit"/> is
    /// clamped between 1 and <see cref="MemoryRetrievalLimits.MaxTopKPerBackend"/>.
    /// </remarks>
    public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
        string tenantId,
        string userId,
        string query,
        string? sessionId,
        int limit,
        CancellationToken cancellationToken = default)
        => SearchVisibleAsync(tenantId, userId, query, sessionId, limit, agentScope: null, cancellationToken);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<MemorySearchResult>> SearchVisibleAsync(
        string tenantId,
        string userId,
        string query,
        string? sessionId,
        int limit,
        string? agentScope,
        CancellationToken cancellationToken = default)
    {
        var terms = SearchTerms(query);
        if (terms.Length == 0)
        {
            return [];
        }

        await using var session = (await DriverForAsync(tenantId, cancellationToken)).AsyncSession();
        var loweredTerms = terms.Select(term => term.ToLowerInvariant()).Distinct().ToList();
        var candidates = await session.ExecuteReadAsync(async tx =>
        {
            // Only memories containing at least one term are candidates, newest first, so a user with more
            // memories than the window still finds a match instead of a random slice.
            var cursor = await tx.RunAsync(
                """
                MATCH (m:Memory {tenantId: $tenantId, userId: $userId})
                WHERE ($sessionId IS NULL OR m.sessionId = $sessionId)
                  AND (m.agentScope IS NULL OR m.agentScope = $agentScope)
                  AND any(term IN $terms WHERE toLower(m.content) CONTAINS term)
                RETURN m
                ORDER BY m.createdAt DESC
                LIMIT 500
                """,
                new { tenantId, userId, sessionId, agentScope, terms = loweredTerms });
            return await cursor.ToListAsync(
                record => record["m"].As<INode>(), cancellationToken: cancellationToken);
        });

        var directResults = candidates
            .Select(node => (Node: node, Score: ScoreMatch(node["content"].As<string>(), terms)))
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenByDescending(candidate => candidate.Node["createdAt"].As<string>())
            .Take(Math.Clamp(limit, 1, MemoryRetrievalLimits.MaxTopKPerBackend))
            .ToList();

        if (directResults.Count == 0)
        {
            return [];
        }

        var directIds = directResults.Select(r => r.Node["id"].As<string>()).ToHashSet();

        var contextResults = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (m:Memory {tenantId: $tenantId, userId: $userId})
                WHERE m.id IN $directIds
                MATCH (m)-[:SAME_SESSION]-(related:Memory)
                WHERE NOT related.id IN $directIds AND (related.agentScope IS NULL OR related.agentScope = $agentScope)
                RETURN DISTINCT related
                LIMIT $contextLimit
                """,
                new
                {
                    tenantId,
                    userId,
                    agentScope,
                    directIds = directIds.ToList(),
                    contextLimit = limit * 2
                });
            return await cursor.ToListAsync(
                record => record["related"].As<INode>(), cancellationToken: cancellationToken);
        });

        // G12: Also traverse [:REFERENCES] to find related chunks
        var graphWalkChunks = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (m:Memory {tenantId: $tenantId, userId: $userId})
                WHERE m.id IN $directIds
                MATCH (m)-[:REFERENCES]->(c:Chunk)
                RETURN DISTINCT c.id AS chunkId, c.content AS content,
                       c.documentId AS documentId, c.chunkIndex AS chunkIndex
                LIMIT $chunkLimit
                """,
                new
                {
                    tenantId,
                    userId,
                    directIds = directIds.ToList(),
                    chunkLimit = limit * 3
                });
            var chunks = new List<(string ChunkId, string Content, string? DocumentId, int? ChunkIndex)>();
            await foreach (var record in cursor)
            {
                chunks.Add((
                    record["chunkId"].As<string>(),
                    record["content"].As<string>(),
                    record["documentId"].As<string?>(),
                    record["chunkIndex"].As<int?>()));
            }
            return chunks;
        });

        var results = directResults
            .Select(r => MapResult(r.Node, r.Score))
            .ToList();

        foreach (var contextNode in contextResults)
        {
            var contextId = contextNode["id"].As<string>();
            if (directIds.Contains(contextId))
            {
                continue;
            }

            directIds.Add(contextId);
            var contextScore = ScoreMatch(contextNode["content"].As<string>(), terms) * 0.5;
            if (contextScore > 0)
            {
                results.Add(MapResult(contextNode, contextScore));
            }
        }

        // G11: Fetch referenced chunks for every result in one query.
        // G12: Graph-walk memory search - also walk [:SAME_SESSION]->[:REFERENCES] to find
        // chunks referenced by related memories (2-hop traversal). The `hop` column keeps direct references
        // ahead of related ones.
        var chunksByMemory = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (m:Memory {tenantId: $tenantId})-[:REFERENCES]->(c:Chunk)
                WHERE m.id IN $ids
                RETURN m.id AS memoryId, 0 AS hop, c.id AS chunkId, c.content AS content,
                       c.documentId AS documentId, c.chunkIndex AS chunkIndex, c.collectionId AS collectionId
                UNION
                MATCH (m:Memory {tenantId: $tenantId})-[:SAME_SESSION]-(related:Memory)-[:REFERENCES]->(c:Chunk)
                WHERE m.id IN $ids AND (related.agentScope IS NULL OR related.agentScope = $agentScope)
                RETURN m.id AS memoryId, 1 AS hop, c.id AS chunkId, c.content AS content,
                       c.documentId AS documentId, c.chunkIndex AS chunkIndex, c.collectionId AS collectionId
                """,
                new { tenantId, agentScope, ids = results.Select(result => result.Id).ToList() });

            var rows = new List<(string MemoryId, long Hop, ReferencedChunk Chunk)>();
            await foreach (var record in cursor)
            {
                rows.Add((
                    record["memoryId"].As<string>(),
                    record["hop"].As<long>(),
                    new ReferencedChunk(
                        record["chunkId"].As<string>(),
                        record["content"].As<string>(),
                        record["documentId"].As<string?>(),
                        record["chunkIndex"].As<int?>())
                    {
                        CollectionId = Guid.TryParse(record["collectionId"].As<string?>(), out var collectionId) ? collectionId : null
                    }));
            }

            return rows
                .GroupBy(row => row.MemoryId)
                .ToDictionary(
                    group => group.Key,
                    group => group
                        .OrderBy(row => row.Hop)
                        .Select(row => row.Chunk)
                        .DistinctBy(chunk => chunk.ChunkId)
                        .ToList());
        });

        var resultsWithReferences = results
            .Select(result => result with
            {
                ReferencedChunks = chunksByMemory.TryGetValue(result.Id, out var chunks) ? chunks : new List<ReferencedChunk>()
            })
            .ToList();

        return resultsWithReferences
            .OrderByDescending(r => r.Score)
            .Take(Math.Clamp(limit, 1, MemoryRetrievalLimits.MaxTopKPerBackend))
            .ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>Detaches and deletes the <c>:Memory</c> node of the tenant and user; its <c>:Session</c> node and the chunks it referenced stay.</remarks>
    public async Task<bool> DeleteAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        await using var session = (await DriverForAsync(tenantId, cancellationToken)).AsyncSession();
        var result = await session.ExecuteWriteAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (m:Memory {id: $id, tenantId: $tenantId, userId: $userId})
                DETACH DELETE m
                RETURN count(m) AS deleted
                """,
                new { id = memoryId, tenantId, userId });
            var record = await cursor.SingleAsync();
            return record["deleted"].As<int>();
        });

        return result > 0;
    }

    /// <inheritdoc/>
    /// <remarks>Never returns <see langword="null"/>: the graph can always tell.</remarks>
    public async Task<bool?> ExistsAsync(
        string tenantId,
        string userId,
        string memoryId,
        CancellationToken cancellationToken = default)
    {
        await using var session = (await DriverForAsync(tenantId, cancellationToken)).AsyncSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (m:Memory {id: $id, tenantId: $tenantId, userId: $userId})
                RETURN count(m) > 0 AS found
                """,
                new { id = memoryId, tenantId, userId });
            var record = await cursor.SingleAsync();
            return record["found"].As<bool>();
        });
    }

    // Function words that would make nearly every memory a candidate (a substring test finds "a" or "is" in almost any text).
    private static readonly HashSet<string> SearchStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "an", "and", "are", "as", "at", "be", "by", "do", "for", "from", "has", "in", "is", "it", "of", "on", "or", "the", "to", "was",
        "with", "ao", "da", "de", "em", "na", "no", "os", "um", "uma", "que", "se", "el", "la", "un", "una", "con", "del"
    };

    /// <summary>
    /// The whitespace-separated terms of the query that can narrow a search: a term of one letter or a function word matches
    /// nearly every memory as a substring, so it is dropped before the query runs.
    /// </summary>
    internal static string[] SearchTerms(string query)
        => (query ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(term => term.Length >= 2 && !SearchStopWords.Contains(term))
            .ToArray();

    /// <summary>Same term-coverage heuristic as <c>InMemoryFullTextMemoryBackend</c> — see its remarks.</summary>
    private static double ScoreMatch(string content, string[] terms)
    {
        var lowered = content.ToLowerInvariant();
        var hits = terms.Count(term => lowered.Contains(term.ToLowerInvariant()));
        return (double)hits / terms.Length;
    }

    private static MemorySearchResult MapResult(INode node, double score)
        => new(
            node["id"].As<string>(),
            node["content"].As<string>(),
            score,
            node["sessionId"].As<string>(),
            node["category"].As<string>(),
            (int)node["importance"].As<long>(),
            node["reason"].As<string>(),
            DateTimeOffset.TryParse(node["createdAt"].As<string>(), out var createdAt) ? createdAt : null)
        {
            AgentScope = node.Properties.TryGetValue("agentScope", out var agentScope) ? agentScope?.ToString() : null
        };
}
