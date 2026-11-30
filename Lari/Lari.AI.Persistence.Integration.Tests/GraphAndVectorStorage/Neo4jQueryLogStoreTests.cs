using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Graph.Neo4j;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Exercises <see cref="Neo4jQueryLogStore"/> against a real Neo4j instance — skips (rather than fails) when one
/// isn't reachable, same pattern as <see cref="Neo4jGraphDocumentStoreTests"/>.
/// </summary>
public sealed class Neo4jQueryLogStoreTests : IAsyncLifetime
{
    private IDriver? _driver;
    private Neo4jQueryLogStore? _store;
    private Neo4jGraphDocumentStore? _documentStore;
    private readonly string _tenantId = IntegrationInfrastructure.UniqueDatabaseName("tenant");
    private readonly string _otherTenantId = IntegrationInfrastructure.UniqueDatabaseName("tenant");

    public async ValueTask InitializeAsync()
    {
        _driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
        if (_driver is not null)
        {
            _store = new Neo4jQueryLogStore(_driver);
            _documentStore = new Neo4jGraphDocumentStore(_driver);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_driver is not null)
        {
            await using var session = _driver.AsyncSession();
            await session.ExecuteWriteAsync(async tx =>
            {
                await tx.RunAsync(
                    "MATCH (q:QueryLog) WHERE q.tenantId IN $tenantIds DETACH DELETE q",
                    new { tenantIds = new[] { _tenantId, _otherTenantId } });
                await tx.RunAsync(
                    "MATCH (d:Document) WHERE d.tenantId IN $tenantIds DETACH DELETE d",
                    new { tenantIds = new[] { _tenantId, _otherTenantId } });
                return true;
            });
            await _driver.DisposeAsync();
        }
    }

    [Fact]
    public async Task RecordSearchAsync_CreatesQueryLogLinkedToReturnedChunks()
    {
        if (_store is null || _driver is null || _documentStore is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var document = CreateDocument();
        await _documentStore.IndexDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);
        await _store.RecordSearchAsync(Entry(
            "refund policy",
            ($"{document.Id}-0", 0, 0.91),
            ($"{document.Id}-1", 1, 0.72)),
            cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var state = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (q:QueryLog {tenantId: $tenantId})
                OPTIONAL MATCH (q)-[r:RETURNED]->(:Chunk)
                RETURN count(DISTINCT q) AS queries,
                       count(DISTINCT r) AS returned
                """,
                new { tenantId = _tenantId });
            return await cursor.SingleAsync();
        });

        Assert.Equal(1, state["queries"].As<int>());
        Assert.Equal(2, state["returned"].As<int>());

        var edges = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (q:QueryLog {tenantId: $tenantId})-[r:RETURNED]->(c:Chunk)
                RETURN q.text AS text,
                       q.timestamp AS timestamp,
                       c.id AS chunkId,
                       r.position AS position,
                       r.score AS score
                ORDER BY r.position
                """,
                new { tenantId = _tenantId });
            return await cursor.ToListAsync();
        });

        Assert.Equal(2, edges.Count);
        Assert.Equal("refund policy", edges[0]["text"].As<string>());
        Assert.False(string.IsNullOrWhiteSpace(edges[0]["timestamp"].As<string>()));
        Assert.Equal($"{document.Id}-0", edges[0]["chunkId"].As<string>());
        Assert.Equal(0, edges[0]["position"].As<int>());
        Assert.Equal(0.91, edges[0]["score"].As<double>());
        Assert.Equal($"{document.Id}-1", edges[1]["chunkId"].As<string>());
        Assert.Equal(1, edges[1]["position"].As<int>());
        Assert.Equal(0.72, edges[1]["score"].As<double>());
    }

    [Fact]
    public async Task RecordSearchAsync_ThreeSearches_CreateThreeQueryLogNodes()
    {
        if (_store is null || _driver is null || _documentStore is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var document = CreateDocument();
        await _documentStore.IndexDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);

        for (var index = 0; index < 3; index++)
        {
            await _store.RecordSearchAsync(
                Entry($"search {index}", ($"{document.Id}-0", 0, 0.80 + index * 0.05)),
                cancellationToken: TestContext.Current.CancellationToken);
        }

        await using var session = _driver.AsyncSession();
        var count = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                "MATCH (q:QueryLog {tenantId: $tenantId}) RETURN count(q) AS queries",
                new { tenantId = _tenantId });
            return (await cursor.SingleAsync())["queries"].As<int>();
        });

        Assert.Equal(3, count);
    }

    [Fact]
    public async Task RecordSearchAsync_UnknownChunkId_CreatesQueryLogWithoutEdges()
    {
        if (_store is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        await _store.RecordSearchAsync(
            Entry("lone query", ("no-such-chunk-id", 0, 0.50)),
            cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var state = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (q:QueryLog {tenantId: $tenantId})
                OPTIONAL MATCH (q)-[r:RETURNED]->(:Chunk)
                RETURN count(DISTINCT q) AS queries, count(DISTINCT r) AS returned
                """,
                new { tenantId = _tenantId });
            return await cursor.SingleAsync();
        });

        Assert.Equal(1, state["queries"].As<int>());
        Assert.Equal(0, state["returned"].As<int>());
    }

    [Fact]
    public async Task RecordSearchAsync_TenantIsolation_OnlyLinksOwnTenantChunks()
    {
        if (_store is null || _driver is null || _documentStore is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var document = CreateDocument();
        await _documentStore.IndexDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);

        // Another tenant records a search whose chunk id collides with the
        // first tenant's chunk: the edge must not be created.
        await _store.RecordSearchAsync(
            new QueryLogEntry(
                Guid.CreateVersion7(),
                _otherTenantId,
                "cross tenant",
                DateTimeOffset.UtcNow,
                [new QueryLogResult($"{document.Id}-0", 0, 0.99)]),
            cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var state = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (q:QueryLog)
                OPTIONAL MATCH (q)-[r:RETURNED]->(c:Chunk)
                WHERE q.tenantId = $otherTenantId
                RETURN count(DISTINCT q) AS queries, count(DISTINCT r) AS returned
                """,
                new { otherTenantId = _otherTenantId });
            return await cursor.SingleAsync();
        });

        Assert.Equal(1, state["queries"].As<int>());
        Assert.Equal(0, state["returned"].As<int>());
    }

    private GraphDocument CreateDocument()
    {
        var id = Guid.CreateVersion7();
        return new GraphDocument(
            id,
            _tenantId,
            "Policy handbook",
            "policies.md",
            [
                new GraphChunk($"{id}-0", 0, "Refunds are approved within thirty days.", "Policies > Refunds", "paragraph"),
                new GraphChunk($"{id}-1", 1, "Store credit expires after one year.", "Policies > Refunds", "paragraph")
            ]);
    }

    private QueryLogEntry Entry(
        string text,
        params (string ChunkId, int Position, double Score)[] results)
        => new(
            Guid.CreateVersion7(),
            _tenantId,
            text,
            DateTimeOffset.UtcNow,
            results
                .Select(result => new QueryLogResult(result.ChunkId, result.Position, result.Score))
                .ToArray());
}
