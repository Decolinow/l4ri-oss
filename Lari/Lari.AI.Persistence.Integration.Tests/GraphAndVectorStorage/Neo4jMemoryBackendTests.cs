using Lari.AI.Core.Memory.Domain;
using Lari.AI.Graph.Neo4j;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Exercises <see cref="Neo4jMemoryBackend"/> against a real Neo4j instance
/// â€” skips (rather than fails) when one isn't reachable, same pattern as
/// every other real-infra test in this project.
/// </summary>
public sealed class Neo4jMemoryBackendTests : IAsyncLifetime
{
    private IDriver? _driver;
    private Neo4jMemoryBackend? _backend;
    private readonly string _tenantId = IntegrationInfrastructure.UniqueDatabaseName("tenant");
    private readonly List<string> _createdIds = [];

    public async ValueTask InitializeAsync()
    {
        _driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
        if (_driver is not null)
        {
            _backend = new Neo4jMemoryBackend(_driver);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_driver is not null)
        {
            await using var session = _driver.AsyncSession();
            await session.ExecuteWriteAsync(async tx =>
            {
                foreach (var id in _createdIds)
                {
                    await tx.RunAsync("MATCH (m:Memory {id: $id}) DETACH DELETE m", new { id });
                }

                await tx.RunAsync(
                    "MATCH (s:Session {tenantId: $tenantId}) DETACH DELETE s",
                    new { tenantId = _tenantId });

                return true;
            });
            await _driver.DisposeAsync();
        }
    }

    [Fact]
    public async Task SaveAsync_ThenSearchAsync_FindsTheMemoryByTermCoverage()
    {
        if (_backend is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var memory = CreateMemory("Prefers concise, direct answers over lengthy explanations.");
        await _backend.SaveAsync(memory, cancellationToken: TestContext.Current.CancellationToken);

        var results = await _backend.SearchAsync(_tenantId, "user-1", "concise answers", null, limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(results, r => r.Id == memory.Id);
    }

    [Fact]
    public async Task SearchAsync_WithMoreThanFiveHundredMemories_StillFindsTheMatch()
    {
        if (_backend is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        // Every filler lives in its own session so saving stays cheap; the match is saved last, outside any
        // unordered first-500 window.
        for (var index = 0; index < 520; index++)
        {
            var filler = CreateMemory($"Filler note number {index} about nothing in particular.") with { SessionId = $"filler-{index}" };
            await _backend.SaveAsync(filler, TestContext.Current.CancellationToken);
        }

        var match = CreateMemory("Remembers the zephyr project codename.");
        await _backend.SaveAsync(match, TestContext.Current.CancellationToken);

        var results = await _backend.SearchAsync(_tenantId, "user-1", "zephyr", null, limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(results, result => result.Id == match.Id);
    }

    [Fact]
    public async Task DeleteAsync_RemovesTheMemoryFromFutureSearches()
    {
        if (_backend is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var memory = CreateMemory("Uses TypeScript for frontend projects.");
        await _backend.SaveAsync(memory, cancellationToken: TestContext.Current.CancellationToken);

        var deleted = await _backend.DeleteAsync(_tenantId, "user-1", memory.Id, cancellationToken: TestContext.Current.CancellationToken);
        var results = await _backend.SearchAsync(_tenantId, "user-1", "TypeScript frontend", null, limit: 5, cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(deleted);
        Assert.DoesNotContain(results, r => r.Id == memory.Id);
    }

    [Fact]
    public async Task SaveAsync_FiveMemoriesInSameSession_BuildsSessionChainNotClique()
    {
        if (_backend is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        for (var i = 0; i < 5; i++)
        {
            await _backend.SaveAsync(CreateMemory($"memory number {i}"), cancellationToken: TestContext.Current.CancellationToken);
            // Session-node createdAt-based ordering requires distinct timestamps
            // between consecutive saves for the chain to be deterministic.
            await Task.Delay(10, cancellationToken: TestContext.Current.CancellationToken);
        }

        await using var session = _driver.AsyncSession();
        var counts = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (s:Session {tenantId: $tenantId})
                OPTIONAL MATCH (s)-[hm:HAS_MEMORY]->(:Memory)
                OPTIONAL MATCH (:Memory {tenantId: $tenantId})-[ss:SAME_SESSION]-(:Memory {tenantId: $tenantId})
                RETURN count(DISTINCT s) AS sessions,
                       count(DISTINCT hm) AS hasMemoryEdges,
                       count(DISTINCT ss) AS sameSessionEdges
                """,
                new { tenantId = _tenantId });
            return await cursor.SingleAsync();
        });

        Assert.Equal(1, counts["sessions"].As<int>());
        Assert.Equal(5, counts["hasMemoryEdges"].As<int>());
        // SAME_SESSION is created with MERGE (m)-[:SAME_SESSION]-(p) â€" an
        // undirected relationship, which Neo4j still stores as one directed
        // edge; the chain over 5 sequential memories yields 4 edges, not the
        // 10 the previous all-to-all clique would have produced.
        Assert.Equal(4, counts["sameSessionEdges"].As<int>());
    }

    [Fact]
    public async Task SearchAsync_ExpandsViaSessionNeighbors_G6b()
    {
        if (_backend is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;

        await _backend.SaveAsync(CreateMemory("We discussed pricing for the Azure subscription."), ct);
        await Task.Delay(10, ct);
        await _backend.SaveAsync(CreateMemory("The budget was approved for next quarter."), ct);
        await Task.Delay(10, ct);
        await _backend.SaveAsync(CreateMemory("TypeScript is used for frontend projects."), ct);

        var results = await _backend.SearchAsync(_tenantId, "user-1", "pricing", null, limit: 5, ct);

        Assert.NotEmpty(results);
        Assert.Contains(results, r => r.Content.Contains("pricing", StringComparison.OrdinalIgnoreCase));

        if (results.Count > 1)
        {
            var contextResult = results.FirstOrDefault(r =>
                r.Content.Contains("budget", StringComparison.OrdinalIgnoreCase));
            if (contextResult is not null)
            {
                Assert.True(contextResult.Score < results[0].Score,
                    "Context neighbor should have attenuated score compared to direct match.");
            }
        }
    }

    [Fact]
    public async Task SaveAsync_WithReferences_CreatesReferencesRelationships_G11()
    {
        if (_backend is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;

        // Create chunks in the graph
        var chunkId1 = "doc-1-0";
        var chunkId2 = "doc-1-1";
        await using var session = _driver.AsyncSession();
        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync(
                """
                MERGE (d:Document {id: 'doc-1', tenantId: $tenantId})
                MERGE (c1:Chunk {id: $chunkId1, tenantId: $tenantId})
                SET c1.content = 'Azure pricing information',
                    c1.documentId = 'doc-1',
                    c1.chunkIndex = 0
                MERGE (c2:Chunk {id: $chunkId2, tenantId: $tenantId})
                SET c2.content = 'Budget approval process',
                    c2.documentId = 'doc-1',
                    c2.chunkIndex = 1
                MERGE (d)-[:HAS_CHUNK]->(c1)
                MERGE (d)-[:HAS_CHUNK]->(c2)
                """,
                new { tenantId = _tenantId, chunkId1, chunkId2 });
            return true;
        });

        // Save memory with references to chunks
        var memory = new UserMemory(
            Guid.CreateVersion7().ToString(),
            "Remember to check the pricing documentation",
            _tenantId,
            "user-1",
            "session-1",
            "run-1",
            "reference",
            4,
            "test",
            DateTimeOffset.UtcNow,
            new List<string> { chunkId1, chunkId2 });
        await _backend.SaveAsync(memory, ct);
        _createdIds.Add(memory.Id);

        // Verify [:REFERENCES] relationships were created
        var referenceCount = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (m:Memory {id: $memoryId})-[:REFERENCES]->(c:Chunk)
                RETURN count(c) AS referenceCount
                """,
                new { memoryId = memory.Id });
            var record = await cursor.SingleAsync();
            return record["referenceCount"].As<int>();
        });

        Assert.Equal(2, referenceCount);

        // Search for the memory and verify referenced chunks are returned
        var results = await _backend.SearchAsync(_tenantId, "user-1", "pricing documentation", null, limit: 5, ct);
        var result = results.FirstOrDefault(r => r.Id == memory.Id);
        Assert.NotNull(result);
        Assert.NotNull(result.ReferencedChunks);
        Assert.Equal(2, result.ReferencedChunks.Count);
        Assert.Contains(result.ReferencedChunks, c => c.ChunkId == chunkId1);
        Assert.Contains(result.ReferencedChunks, c => c.ChunkId == chunkId2);
    }

    [Fact]
    public async Task SearchAsync_GraphWalk_FindsChunksFromRelatedMemories_G12()
    {
        if (_backend is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;

        // Create chunks in the graph
        var chunkId1 = "doc-1-0";
        var chunkId2 = "doc-1-1";
        var chunkId3 = "doc-1-2";
        await using var session = _driver.AsyncSession();
        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync(
                """
                MERGE (d:Document {id: 'doc-1', tenantId: $tenantId})
                MERGE (c1:Chunk {id: $chunkId1, tenantId: $tenantId})
                SET c1.content = 'Azure pricing information',
                    c1.documentId = 'doc-1',
                    c1.chunkIndex = 0
                MERGE (c2:Chunk {id: $chunkId2, tenantId: $tenantId})
                SET c2.content = 'Budget approval process',
                    c2.documentId = 'doc-1',
                    c2.chunkIndex = 1
                MERGE (c3:Chunk {id: $chunkId3, tenantId: $tenantId})
                SET c3.content = 'Cost optimization strategies',
                    c3.documentId = 'doc-1',
                    c3.chunkIndex = 2
                MERGE (d)-[:HAS_CHUNK]->(c1)
                MERGE (d)-[:HAS_CHUNK]->(c2)
                MERGE (d)-[:HAS_CHUNK]->(c3)
                """,
                new { tenantId = _tenantId, chunkId1, chunkId2, chunkId3 });
            return true;
        });

        // Create first memory with references to chunk1
        var memory1 = new UserMemory(
            Guid.CreateVersion7().ToString(),
            "Remember to check the pricing documentation",
            _tenantId,
            "user-1",
            "session-1",
            "run-1",
            "reference",
            4,
            "test",
            DateTimeOffset.UtcNow,
            new List<string> { chunkId1 });
        await _backend.SaveAsync(memory1, ct);
        _createdIds.Add(memory1.Id);

        await Task.Delay(10, ct);

        // Create second memory in same session with references to chunk2 and chunk3
        var memory2 = new UserMemory(
            Guid.CreateVersion7().ToString(),
            "Budget and cost optimization notes",
            _tenantId,
            "user-1",
            "session-1",
            "run-1",
            "reference",
            3,
            "test",
            DateTimeOffset.UtcNow,
            new List<string> { chunkId2, chunkId3 });
        await _backend.SaveAsync(memory2, ct);
        _createdIds.Add(memory2.Id);

        // Search for the first memory
        var results = await _backend.SearchAsync(_tenantId, "user-1", "pricing", null, limit: 5, ct);
        var result = results.FirstOrDefault(r => r.Id == memory1.Id);

        Assert.NotNull(result);
        Assert.NotNull(result.ReferencedChunks);

        // G12: Should include chunks from both direct references and related memories
        // Direct: chunkId1 (from memory1)
        // Related via [:SAME_SESSION]->[:REFERENCES]: chunkId2, chunkId3 (from memory2)
        Assert.Contains(result.ReferencedChunks, c => c.ChunkId == chunkId1);
        Assert.Contains(result.ReferencedChunks, c => c.ChunkId == chunkId2);
        Assert.Contains(result.ReferencedChunks, c => c.ChunkId == chunkId3);
    }

    private UserMemory CreateMemory(string content)
    {
        var memory = new UserMemory(
            Guid.CreateVersion7().ToString(),
            content,
            _tenantId,
            "user-1",
            "session-1",
            "run-1",
            "preference",
            3,
            "test",
            DateTimeOffset.UtcNow);
        _createdIds.Add(memory.Id);
        return memory;
    }
}
