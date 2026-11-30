using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Graph.Neo4j;
using Lari.AI.Graph.Neo4j.Storage;
using Neo4j.Driver;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// Exercises <see cref="EntityGraphRetrievalBackend"/> (G6a) against a real
/// Neo4j instance — skips when one isn't reachable.
/// </summary>
public sealed class EntityGraphRetrievalBackendTests : IAsyncLifetime
{
    private IDriver? _driver;
    private Neo4jGraphDocumentStore? _graphStore;
    private readonly string _tenantId = IntegrationInfrastructure.UniqueDatabaseName("tenant");

    public async ValueTask InitializeAsync()
    {
        _driver = await IntegrationInfrastructure.TryConnectNeo4jAsync();
        if (_driver is not null)
        {
            _graphStore = new Neo4jGraphDocumentStore(_driver);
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
                await tx.RunAsync(
                    "MATCH (e:Entity {tenantId: $tenantId}) DETACH DELETE e",
                    new { tenantId = _tenantId });
                return true;
            });
            await _driver.DisposeAsync();
        }
    }

    [Fact]
    public async Task SearchAsync_WithEntityExtractor_FindsChunksViaMentions()
    {
        if (_graphStore is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;

        var document = new GraphDocument(
            Guid.NewGuid(),
            _tenantId,
            "Azure Guide",
            "azure-guide.md",
            [
                new GraphChunk("doc-0", 0,
                    "Microsoft Azure is a cloud computing platform operated by Microsoft.",
                    "Introduction", null,
                    [new GraphEntity("entity-microsoft", "Microsoft", "Organization", "microsoft")]),
                new GraphChunk("doc-1", 1,
                    "Azure provides services like virtual machines and databases.",
                    "Services", null,
                    [new GraphEntity("entity-azure", "Azure", "Product", "azure")]),
                new GraphChunk("doc-2", 2,
                    "The weather forecast predicts rain tomorrow.",
                    "Appendix", null, null)
            ]);

        await _graphStore.IndexDocumentAsync(document, ct);

        var extractor = new FakeEntityExtractor(
        [
            new GraphEntity("entity-microsoft", "Microsoft", "Organization", "microsoft")
        ]);

        var backend = new EntityGraphRetrievalBackend(_driver, _graphStore, extractor);
        var results = await backend.SearchAsync(_tenantId, "Tell me about Microsoft", 10, cancellationToken: ct);

        Assert.NotEmpty(results);
        Assert.All(results, r =>
        {
            Assert.Equal("graph_entity", r.Strategy);
            Assert.True(r.Score > 0);
            Assert.Contains("Microsoft", r.Content, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SearchAsync_WithAnAlreadyCancelledToken_Throws(bool withExtractor)
    {
        if (_graphStore is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var document = new GraphDocument(
            Guid.NewGuid(),
            _tenantId,
            "Cancel Doc",
            "cancel.md",
            [
                new GraphChunk("doc-0", 0, "Microsoft Azure documentation.", null, null,
                    [new GraphEntity("entity-microsoft", "Microsoft", "Organization", "microsoft")])
            ]);
        await _graphStore.IndexDocumentAsync(document, TestContext.Current.CancellationToken);
        IEntityExtractor? extractor = withExtractor
            ? new FakeEntityExtractor([new GraphEntity("entity-microsoft", "Microsoft", "Organization", "microsoft")])
            : null;
        var backend = new EntityGraphRetrievalBackend(_driver, _graphStore, extractor);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => backend.SearchAsync(_tenantId, "Microsoft", 10, cancellationToken: cts.Token));
    }

    [Fact]
    public async Task GraphStoreReadsAndWrites_WithAnAlreadyCancelledToken_Throw()
    {
        if (_graphStore is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var document = new GraphDocument(Guid.NewGuid(), _tenantId, "Doc", "doc.md", []);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _graphStore.SearchAsync(_tenantId, "x", 5, null, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _graphStore.GetChunkEntitiesAsync(_tenantId, "doc-0", cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _graphStore.IndexDocumentAsync(document, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _graphStore.DeleteDocumentAsync(_tenantId, document.Id, cts.Token));
    }

    [Fact]
    public async Task SearchAsync_WithoutEntityExtractor_FallsBackToGraphStore()
    {
        if (_graphStore is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;

        var document = new GraphDocument(
            Guid.NewGuid(),
            _tenantId,
            "Test Doc",
            "test.md",
            [
                new GraphChunk("doc-0", 0,
                    "Azure cloud services documentation.",
                    null, null, null)
            ]);

        await _graphStore.IndexDocumentAsync(document, ct);

        var backend = new EntityGraphRetrievalBackend(_driver, _graphStore, entityExtractor: null);
        var results = await backend.SearchAsync(_tenantId, "Azure", 10, cancellationToken: ct);

        Assert.NotEmpty(results);
        Assert.Equal("graph", results[0].Strategy);
    }

    [Fact]
    public async Task SearchAsync_MultipleEntityMatches_ScoresHigher()
    {
        if (_graphStore is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;

        var document = new GraphDocument(
            Guid.NewGuid(),
            _tenantId,
            "Multi-Entity Doc",
            "multi.md",
            [
                new GraphChunk("doc-0", 0,
                    "Microsoft Azure is operated by Microsoft Corporation.",
                    null, null,
                    [
                        new GraphEntity("entity-microsoft", "Microsoft", "Organization", "microsoft"),
                        new GraphEntity("entity-azure", "Azure", "Product", "azure")
                    ]),
                new GraphChunk("doc-1", 1,
                    "Microsoft has many products.",
                    null, null,
                    [new GraphEntity("entity-microsoft2", "Microsoft", "Organization", "microsoft")])
            ]);

        await _graphStore.IndexDocumentAsync(document, ct);

        var extractor = new FakeEntityExtractor(
        [
            new GraphEntity("entity-microsoft", "Microsoft", "Organization", "microsoft"),
            new GraphEntity("entity-azure", "Azure", "Product", "azure")
        ]);

        var backend = new EntityGraphRetrievalBackend(_driver, _graphStore, extractor);
        var results = await backend.SearchAsync(_tenantId, "Microsoft Azure", 10, cancellationToken: ct);

        Assert.True(results.Count >= 1);
        if (results.Count >= 2)
        {
            Assert.True(results[0].Score >= results[1].Score,
                "Chunk mentioning both entities should score higher or equal.");
        }
    }

    [Fact]
    public async Task SearchAsync_ReturnsOnlyChunksOfTheRequestedCollection()
    {
        if (_graphStore is null || _driver is null)
        {
            Assert.Skip($"Neo4j at {IntegrationInfrastructure.Neo4jEndpointForDiagnostics} is not reachable.");
        }

        var ct = TestContext.Current.CancellationToken;
        var collectionA = Guid.NewGuid();
        var collectionB = Guid.NewGuid();
        var documentA = CollectionDocument(collectionA, "Cloud pricing is explained by Microsoft in guide A.");
        var documentB = CollectionDocument(collectionB, "Cloud pricing is explained by Microsoft in guide B.");
        await _graphStore.IndexDocumentAsync(documentA, ct);
        await _graphStore.IndexDocumentAsync(documentB, ct);
        var extractor = new FakeEntityExtractor(
        [
            new GraphEntity("entity-microsoft", "Microsoft", "Organization", "microsoft")
        ]);
        var backend = new EntityGraphRetrievalBackend(_driver, _graphStore, extractor);
        var withoutExtractor = new EntityGraphRetrievalBackend(_driver, _graphStore, entityExtractor: null);

        var results = await backend.SearchAsync(_tenantId, "Microsoft pricing", 10, collectionA, ct);
        var fallback = await withoutExtractor.SearchAsync(_tenantId, "Cloud pricing", 10, collectionA, ct);

        Assert.All(results, r => Assert.StartsWith($"{documentA.Id}-", r.Id));
        Assert.NotEmpty(results);
        Assert.All(fallback, r => Assert.StartsWith($"{documentA.Id}-", r.Id));
        Assert.NotEmpty(fallback);

        await _graphStore.DeleteDocumentAsync(_tenantId, documentB.Id, ct);
        var afterDelete = await backend.SearchAsync(_tenantId, "Microsoft pricing", 10, collectionA, ct);
        Assert.All(afterDelete, r => Assert.StartsWith($"{documentA.Id}-", r.Id));
        Assert.NotEmpty(afterDelete);
    }

    private GraphDocument CollectionDocument(Guid collectionId, string content)
    {
        var id = Guid.NewGuid();
        return new GraphDocument(
            id,
            _tenantId,
            "Guide",
            "guide.md",
            [
                new GraphChunk($"{id}-0", 0, content, null, null,
                    [new GraphEntity("entity-microsoft", "Microsoft", "Organization", "microsoft")])
            ])
        {
            CollectionId = collectionId
        };
    }

    private sealed class FakeEntityExtractor(IReadOnlyList<GraphEntity> entities) : IEntityExtractor
    {
        public string Name => "fake";
        public Task<IReadOnlyList<GraphEntity>> ExtractAsync(string content, CancellationToken cancellationToken = default)
            => Task.FromResult(entities);
    }
}
