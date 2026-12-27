using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Graph.Neo4j;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Exercises <see cref="Neo4jGraphDocumentStore"/> against a real Neo4j instance — skips (rather than fails) when one
/// isn't reachable, same pattern as <see cref="Neo4jMemoryBackendTests"/>.
/// </summary>
public sealed class Neo4jGraphDocumentStoreTests : IAsyncLifetime
{
    private IDriver? _driver;
    private Neo4jGraphDocumentStore? _store;
    private readonly string _tenantId = IntegrationInfrastructure.UniqueDatabaseName("tenant");

    public async ValueTask InitializeAsync()
    {
        _driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
        if (_driver is not null)
        {
            _store = new Neo4jGraphDocumentStore(_driver);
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
                    "MATCH (d:Document {tenantId: $tenantId}) DETACH DELETE d",
                    new { tenantId = _tenantId });
                return true;
            });
            await _driver.DisposeAsync();
        }
    }

    [Fact]
    public async Task IndexDocumentAsync_CreatesTheEntityUniquenessConstraint()
    {
        if (_store is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        await _store.IndexDocumentAsync(CreateDocument(), cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var cursor = await session.RunAsync(
            "SHOW CONSTRAINTS YIELD name, type, labelsOrTypes, properties WHERE name = 'lari_entity_identity' RETURN type, labelsOrTypes, properties");
        var rows = await cursor.ToListAsync(TestContext.Current.CancellationToken);
        var row = Assert.Single(rows);
        // Neo4j 5 names the type UNIQUENESS; later servers add the entity it applies to (NODE_PROPERTY_UNIQUENESS).
        Assert.EndsWith("UNIQUENESS", row["type"].As<string>(), StringComparison.Ordinal);
        Assert.Equal(["Entity"], row["labelsOrTypes"].As<List<string>>());
        Assert.Equal(["tenantId", "normalizedName"], row["properties"].As<List<string>>());
    }

    [Fact]
    public async Task IndexDocumentAsync_CreatesDocumentChunkAndSectionGraph()
    {
        if (_store is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var document = CreateDocument();
        await _store.IndexDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var counts = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (d:Document {id: $documentId, tenantId: $tenantId})
                OPTIONAL MATCH (d)-[hc:HAS_CHUNK]->(:Chunk)
                OPTIONAL MATCH (:Chunk {tenantId: $tenantId})-[nc:NEXT_CHUNK]->(:Chunk {tenantId: $tenantId})
                OPTIONAL MATCH (:Chunk {tenantId: $tenantId})-[ss:SAME_SECTION]-(:Chunk {tenantId: $tenantId})
                RETURN count(DISTINCT d) AS documents,
                       count(DISTINCT hc) AS hasChunkEdges,
                       count(DISTINCT nc) AS nextChunkEdges,
                       count(DISTINCT ss) AS sameSectionEdges
                """,
                new { documentId = document.Id.ToString(), tenantId = _tenantId });
            return await cursor.SingleAsync();
        });

        Assert.Equal(1, counts["documents"].As<int>());
        Assert.Equal(4, counts["hasChunkEdges"].As<int>());
        // N-1 for 4 chunks.
        Assert.Equal(3, counts["nextChunkEdges"].As<int>());
        // One chain edge: 0→1 share "Policies > Refunds"; 2 ("Appendix") and
        // 3 (no section) don't chain.
        Assert.Equal(1, counts["sameSectionEdges"].As<int>());
    }

    [Fact]
    public async Task IndexDocumentAsync_StoresChunkMetadataAndTenantIsolation()
    {
        if (_store is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var document = CreateDocument();
        await _store.IndexDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var chunks = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (d:Document {id: $documentId, tenantId: $tenantId})-[:HAS_CHUNK]->(c:Chunk)
                RETURN c.chunkIndex AS chunkIndex,
                       coalesce(c.sectionPath, '') AS sectionPath,
                       c.blockType AS blockType
                ORDER BY c.chunkIndex
                """,
                new { documentId = document.Id.ToString(), tenantId = _tenantId });
            return await cursor.ToListAsync();
        });

        Assert.Equal(4, chunks.Count);
        Assert.Equal("Policies > Refunds", chunks[0]["sectionPath"].As<string>());
        Assert.Equal("paragraph, quote", chunks[0]["blockType"].As<string>());
        Assert.Equal("", chunks[3]["sectionPath"].As<string>());

        // Every chunk of this document must carry exactly this tenant id.
        var tenantIds = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                "MATCH (c:Chunk) WHERE c.id STARTS WITH $prefix RETURN DISTINCT c.tenantId AS tenantId",
                new { prefix = $"{document.Id}-" });
            return await cursor.ToListAsync();
        });
        Assert.Single(tenantIds);
        Assert.Equal(_tenantId, tenantIds[0]["tenantId"].As<string>());
    }

    [Fact]
    public async Task IndexDocumentAsync_StoresTheCollectionId()
    {
        if (_store is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var collectionId = Guid.NewGuid();
        var document = CreateDocument() with { CollectionId = collectionId };
        await _store.IndexDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var rows = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (d:Document {id: $documentId, tenantId: $tenantId})-[:HAS_CHUNK]->(c:Chunk)
                RETURN d.collectionId AS documentCollection, c.collectionId AS chunkCollection
                """,
                new { documentId = document.Id.ToString(), tenantId = _tenantId });
            return await cursor.ToListAsync();
        });

        Assert.Equal(4, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal(collectionId.ToString(), row["documentCollection"].As<string>());
            Assert.Equal(collectionId.ToString(), row["chunkCollection"].As<string>());
        });
    }

    [Fact]
    public async Task IndexDocumentAsync_Reindexing_OverwritesWithoutOrphans()
    {
        if (_store is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var document = CreateDocument();
        await _store.IndexDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);

        var reindexed = document with
        {
            Title = "Policy handbook (v2)",
            Chunks =
            [
                new GraphChunk($"{document.Id}-0", 0, "First refund paragraph (edited)", "Policies > Refunds", "paragraph"),
                new GraphChunk($"{document.Id}-1", 1, "Second refund paragraph", "Policies > Refunds", "paragraph")
            ]
        };
        await _store.IndexDocumentAsync(reindexed, cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var state = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (d:Document {id: $documentId, tenantId: $tenantId})
                OPTIONAL MATCH (d)-[hc:HAS_CHUNK]->(c:Chunk)
                OPTIONAL MATCH (c)-[nc:NEXT_CHUNK]->(:Chunk)
                OPTIONAL MATCH (c)-[ss:SAME_SECTION]-(:Chunk)
                RETURN d.title AS title,
                       count(DISTINCT hc) AS hasChunkEdges,
                       count(DISTINCT nc) AS nextChunkEdges,
                       count(DISTINCT ss) AS sameSectionEdges
                """,
                new { documentId = document.Id.ToString(), tenantId = _tenantId });
            return await cursor.SingleAsync();
        });

        Assert.Equal("Policy handbook (v2)", state["title"].As<string>());
        Assert.Equal(2, state["hasChunkEdges"].As<int>());
        Assert.Equal(1, state["nextChunkEdges"].As<int>());
        Assert.Equal(1, state["sameSectionEdges"].As<int>());

        var content = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                "MATCH (c:Chunk {id: $chunkId}) RETURN c.content AS content",
                new { chunkId = $"{document.Id}-0" });
            return (await cursor.SingleAsync())["content"].As<string>();
        });
        Assert.Equal("First refund paragraph (edited)", content);
    }

    [Fact]
    public async Task DeleteDocumentAsync_CascadesToChunks()
    {
        if (_store is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var document = CreateDocument();
        await _store.IndexDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);
        await _store.DeleteDocumentAsync(_tenantId, document.Id, cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var counts = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (d:Document {tenantId: $tenantId})
                OPTIONAL MATCH (c:Chunk {tenantId: $tenantId})
                RETURN count(DISTINCT d) AS documents, count(DISTINCT c) AS chunks
                """,
                new { tenantId = _tenantId });
            return await cursor.SingleAsync();
        });

        Assert.Equal(0, counts["documents"].As<int>());
        Assert.Equal(0, counts["chunks"].As<int>());
    }

    [Fact]
    public async Task IndexDocumentAsync_CreatesEntityNodesAndMentions()
    {
        if (_store is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var document = CreateDocumentWithEntities();
        await _store.IndexDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var state = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (d:Document {id: $documentId, tenantId: $tenantId})-[:HAS_CHUNK]->(c:Chunk)
                OPTIONAL MATCH (c)-[m:MENTIONS]->(e:Entity)
                RETURN count(DISTINCT e) AS entities,
                       count(DISTINCT m) AS mentions
                """,
                new { documentId = document.Id.ToString(), tenantId = _tenantId });
            return await cursor.SingleAsync();
        });

        Assert.Equal(2, state["entities"].As<int>());
        Assert.Equal(3, state["mentions"].As<int>());

        var entities = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (e:Entity {tenantId: $tenantId})
                RETURN e.normalizedName AS normalizedName,
                       e.name AS name,
                       e.type AS type,
                       e.id AS id
                ORDER BY e.normalizedName
                """,
                new { tenantId = _tenantId });
            return await cursor.ToListAsync();
        });

        Assert.Equal(2, entities.Count);
        Assert.Equal("finance team", entities[0]["normalizedName"].As<string>());
        Assert.Equal("Finance Team", entities[0]["name"].As<string>());
        Assert.Equal("organization", entities[0]["type"].As<string>());
        Assert.Equal("entity-finance-team", entities[0]["id"].As<string>());
        Assert.Equal("refund policy", entities[1]["normalizedName"].As<string>());
    }

    [Fact]
    public async Task IndexDocumentAsync_Reindexing_MergesEntitiesAndPrunesOrphans()
    {
        if (_store is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var document = CreateDocumentWithEntities();
        await _store.IndexDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);

        var reindexed = document with
        {
            Chunks =
            [
                new GraphChunk(
                    $"{document.Id}-0",
                    0,
                    "Refunds are approved by the Finance Team.",
                    "Policies > Refunds",
                    "paragraph",
                    [new GraphEntity("entity-finance-team", "Finance Team", "organization", "finance team")])
            ]
        };
        await _store.IndexDocumentAsync(reindexed, cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var state = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (e:Entity {tenantId: $tenantId})
                OPTIONAL MATCH (e)<-[m:MENTIONS]-()
                RETURN collect(e.normalizedName) AS names,
                       count(DISTINCT e) AS entities,
                       count(DISTINCT m) AS mentions
                """,
                new { tenantId = _tenantId });
            return await cursor.SingleAsync();
        });

        // "refund policy" is no longer mentioned anywhere: it must be pruned.
        var names = state["names"].As<List<string>>();
        Assert.Equal(["finance team"], names);
        Assert.Equal(1, state["entities"].As<int>());
        Assert.Equal(1, state["mentions"].As<int>());
    }

    [Fact]
    public async Task DeleteDocumentAsync_RemovesOrphanedEntitiesOnly()
    {
        if (_store is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var document = CreateDocumentWithEntities();
        var sharing = CreateSharingDocument();
        await _store.IndexDocumentAsync(document, cancellationToken: TestContext.Current.CancellationToken);
        await _store.IndexDocumentAsync(sharing, cancellationToken: TestContext.Current.CancellationToken);

        await _store.DeleteDocumentAsync(_tenantId, document.Id, cancellationToken: TestContext.Current.CancellationToken);

        await using var session = _driver.AsyncSession();
        var state = await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                """
                MATCH (e:Entity {tenantId: $tenantId})
                OPTIONAL MATCH (e)<-[m:MENTIONS]-()
                WITH e, m
                ORDER BY e.normalizedName
                RETURN collect(DISTINCT e.normalizedName) AS names,
                       count(DISTINCT m) AS mentions
                """,
                new { tenantId = _tenantId });
            return await cursor.SingleAsync();
        });

        // "finance team" is still mentioned by the surviving document;
        // "refund policy" only existed in the deleted one, so it is pruned.
        var names = state["names"].As<List<string>>();
        Assert.Equal(["finance team", "store credit"], names);
        Assert.Equal(2, state["mentions"].As<int>());
    }

    private GraphDocument CreateSharingDocument()
    {
        var id = Guid.CreateVersion7();
        return new GraphDocument(
            id,
            _tenantId,
            "Store handbook",
            "store.md",
            [
                new GraphChunk(
                    $"{id}-0",
                    0,
                    "Store credit is issued by the Finance Team.",
                    "Policies > Store",
                    "paragraph",
                    [
                        new GraphEntity("entity-store-credit", "Store credit", "product", "store credit"),
                        new GraphEntity("entity-finance-team", "Finance Team", "organization", "finance team")
                    ])
            ]);
    }

    [Fact]
    public async Task SearchAsync_MatchesTheTermsOfAQuestion_IgnoresCaseAndRanksByTermsMatched()
    {
        if (_store is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;
        var document = CreateDocumentWithEntities();
        await _store.IndexDocumentAsync(document, cancellationToken: ct);

        var results = await _store.SearchAsync(_tenantId, "Who APPROVED the refund policy for store credit?", cancellationToken: ct);

        Assert.Equal([$"{document.Id}-1", $"{document.Id}-0"], results.Select(chunk => chunk.Id));
        Assert.Equal("Policy handbook", results[0].DocumentTitle);

        // A term matches a whole word, and the name of a mentioned entity counts as well as the text.
        Assert.Empty(await _store.SearchAsync(_tenantId, "fund appro", cancellationToken: ct));
        var byEntity = await _store.SearchAsync(_tenantId, "finance", cancellationToken: ct);
        Assert.Equal([$"{document.Id}-0", $"{document.Id}-1"], byEntity.Select(chunk => chunk.Id));
        Assert.Empty(await _store.SearchAsync(_tenantId, "what is the", cancellationToken: ct));
    }

    private GraphDocument CreateDocumentWithEntities()
    {
        var id = Guid.CreateVersion7();
        return new GraphDocument(
            id,
            _tenantId,
            "Policy handbook",
            "policies.md",
            [
                new GraphChunk(
                    $"{id}-0",
                    0,
                    "Refunds are approved by the Finance Team.",
                    "Policies > Refunds",
                    "paragraph",
                    [new GraphEntity("entity-finance-team", "Finance Team", "organization", "finance team")]),
                new GraphChunk(
                    $"{id}-1",
                    1,
                    "The Refund Policy covers store credit.",
                    "Policies > Refunds",
                    "paragraph",
                    [
                        new GraphEntity("entity-refund-policy", "Refund Policy", "policy", "refund policy"),
                        new GraphEntity("entity-finance-team", "Finance Team", "organization", "finance team")
                    ])
            ]);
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
                new GraphChunk($"{id}-0", 0, "First refund paragraph", "Policies > Refunds", "paragraph, quote"),
                new GraphChunk($"{id}-1", 1, "Second refund paragraph", "Policies > Refunds", "paragraph"),
                new GraphChunk($"{id}-2", 2, "Appendix note one", "Appendix", "paragraph"),
                new GraphChunk($"{id}-3", 3, "Appendix note two", null, "list")
            ]);
    }
}
