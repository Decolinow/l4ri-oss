using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Neo4j.Driver;

namespace Lari.AI.Graph.Neo4j.Storage;

/// <summary>
/// Query-log store. Each recorded search
/// becomes a <c>:QueryLog</c> node (tenant-scoped, with query text + UTC
/// timestamp) linked via <c>[:RETURNED {position, score}]</c> to the
/// <c>:Chunk</c> nodes it returned. Chunk ids are the deterministic
/// <c>{documentId}-{chunkIndex}</c> ids G1 uses for <c>:Chunk</c> nodes, not
/// the vector-store record ids. A result whose chunk cannot be resolved (no
/// chunk node, or <see cref="QueryLogResult.ChunkId"/> null) still keeps the
/// query log node but produces no edge — the <c>MATCH</c> simply binds no
/// rows.
/// </summary>
public sealed class Neo4jQueryLogStore : IQueryLogStore
{
    private readonly IDriver _driver;

    /// <inheritdoc/>
    /// <remarks>Always <see cref="ModuleCategory.GraphStorage"/>.</remarks>
    public ModuleCategory? RequiredCategory => ModuleCategory.GraphStorage;

    /// <summary>Creates the store over an existing driver; the store never disposes it.</summary>
    /// <param name="driver">Driver of the Neo4j cluster that holds the query log.</param>
    public Neo4jQueryLogStore(IDriver driver)
    {
        _driver = driver;
    }

    /// <inheritdoc/>
    /// <remarks>Merges the <c>:QueryLog</c> node by id and tenant, so recording the same entry again updates it. Driver errors propagate to the caller.</remarks>
    public async Task RecordSearchAsync(
        QueryLogEntry entry,
        CancellationToken cancellationToken = default)
    {
        var results = entry.Results
            .Select(result => new
            {
                chunkId = result.ChunkId,
                position = result.Position,
                score = result.Score
            })
            .ToArray();

        await using var session = _driver.AsyncSession();
        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync(
                """
                MERGE (q:QueryLog {id: $id, tenantId: $tenantId})
                SET q.text = $text, q.timestamp = $timestamp
                WITH q
                UNWIND $results AS result
                MATCH (c:Chunk {id: result.chunkId, tenantId: $tenantId})
                MERGE (q)-[:RETURNED {position: result.position, score: result.score}]->(c)
                """,
                new
                {
                    id = entry.Id.ToString(),
                    tenantId = entry.TenantId,
                    text = entry.Text,
                    timestamp = entry.Timestamp.ToUniversalTime().ToString("O"),
                    results
                });
            return true;
        });
    }
}
