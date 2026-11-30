using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.VectorStorage.InMemory.Storage;
using Moq;
using Xunit;

namespace Lari.AI.Runtime.Tests.Retrieval.Application;

/// <summary>The inspection service over the in-memory catalog, vector store and graph store.</summary>
public sealed class RagInspectionServiceTests
{
    private const string Tenant = "t1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class SingleVectorResolver(IVectorStore store) : IVectorStoreResolver
    {
        public ValueTask<IVectorStore> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(store);
    }

    private sealed class SingleGraphResolver(IGraphDocumentStore store) : IGraphStoreResolver
    {
        public ValueTask<IGraphStoreHandle> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IGraphStoreHandle>(new DefaultGraphStoreHandle(store, Mock.Of<IGraphRetrievalBackend>()));
    }

    private sealed class NotAnExplorer : IGraphDocumentStore
    {
        public Lari.AI.Core.Modules.Domain.ModuleCategory? RequiredCategory => null;
        public Task IndexDocumentAsync(GraphDocument document, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<GraphChunk>> SearchAsync(
            string tenantId, string query, int limit, Guid? collectionId = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GraphChunk>>([]);
        public Task<IReadOnlyList<GraphEntity>> GetChunkEntitiesAsync(string tenantId, string chunkId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GraphEntity>>([]);
    }

    private sealed class Fixture
    {
        public InMemoryRagCatalogStore Catalog { get; } = new();
        public InMemoryVectorStore Vectors { get; } = new();
        public InMemoryGraphDocumentStore Graph { get; } = new();
        public RagCollectionRecord Collection { get; init; } = null!;
        public RagDocumentRecord Document { get; set; } = null!;

        public RagInspectionService Service(IGraphDocumentStore? graph = null, bool withGraph = true, IEntityExtractor? extractor = null)
            => new(
                Catalog,
                new SingleVectorResolver(Vectors),
                withGraph ? new SingleGraphResolver(graph ?? Graph) : null,
                extractor);
    }

    private static readonly GraphEntity Returns = new("e-returns", "Returns window", "Concept", "returns window");
    private static readonly GraphEntity Refund = new("e-refund", "Refund", "Concept", "refund");

    /// <summary>A ten-chunk document: chunk i has text "chunk i text"; chunks 2, 3 and 4 mention the returns window, 3 and 7 the refund.</summary>
    private static async Task<Fixture> SeedAsync(bool graphIndexed = true, bool vectorPoints = true)
    {
        var collection = new RagCollectionRecord
        {
            Id = Guid.NewGuid(), TenantId = Tenant, Name = "Help center", VectorStoreName = "t1-help", EmbeddingDimensions = 3,
            EmbeddingModuleName = "google-gemini", EmbeddingModel = "gemini-embedding-2"
        };
        var fixture = new Fixture { Collection = collection };
        await fixture.Catalog.UpsertCollectionAsync(collection, Ct);
        await fixture.Vectors.CreateCollectionAsync(collection.VectorStoreName, 3, VectorDistance.Cosine, Ct);

        var documentId = Guid.NewGuid();
        var pointIds = Enumerable.Range(0, 10).Select(_ => Guid.CreateVersion7().ToString()).ToList();
        fixture.Document = new RagDocumentRecord(
            documentId, Tenant, collection.Id, "Returns policy", string.Empty, [], 1, "returns.md", "text/markdown", "body",
            RagDocumentStatus.Ready, pointIds, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        await fixture.Catalog.UpsertDocumentAsync(fixture.Document, Ct);

        if (vectorPoints)
        {
            await fixture.Vectors.UpsertAsync(
                collection.VectorStoreName,
                pointIds.Select((id, index) => new VectorRecord(
                    id,
                    new float[] { 1, index, 0 },
                    new Dictionary<string, object>
                    {
                        [RagMetadataKeys.Content] = $"chunk {index} text",
                        [RagMetadataKeys.DocumentId] = documentId.ToString(),
                        [RagMetadataKeys.ChunkIndex] = index,
                        [RagMetadataKeys.SectionPath] = $"Returns > Part {index}",
                        [RagMetadataKeys.PageStart] = 2,
                        [RagMetadataKeys.PageEnd] = 2,
                        [RagMetadataKeys.CharStart] = 100 * index,
                        [RagMetadataKeys.CharEnd] = 100 * index + 50
                    })),
                Ct);
        }

        if (graphIndexed)
        {
            await fixture.Graph.IndexDocumentAsync(
                new GraphDocument(
                    documentId, Tenant, "Returns policy", "returns.md",
                    Enumerable.Range(0, 10).Select(index => new GraphChunk(
                        $"{documentId}-{index}", index, $"chunk {index} text", null, null,
                        EntitiesOf(index))).ToList())
                { CollectionId = collection.Id },
                Ct);
        }

        return fixture;
    }

    private static IReadOnlyList<GraphEntity> EntitiesOf(int index)
    {
        var entities = new List<GraphEntity>();
        if (index is 2 or 3 or 4) entities.Add(Returns);
        if (index is 3 or 7) entities.Add(Refund);
        return entities;
    }

    [Fact]
    public async Task ChunkViewUsesChunkIdsForThePointAndTheDocumentRecordForTheCollection()
    {
        var fixture = await SeedAsync();

        var view = await fixture.Service().GetChunkAsync(Tenant, fixture.Document.Id, 3, 10, includeVector: false, Ct);

        Assert.NotNull(view);
        Assert.Equal(fixture.Document.ChunkIds[3], view!.Embedding.PointId);
        Assert.Equal("t1-help", view.Embedding.VectorStoreName);
        Assert.Equal(3, view.Embedding.Dimensions);
        Assert.Equal("Cosine", view.Embedding.Distance);
        Assert.Equal("google-gemini", view.Embedding.EmbeddingModuleName);
        Assert.Equal("gemini-embedding-2", view.Embedding.EmbeddingModel);
        Assert.True(view.Embedding.Found);
        Assert.Contains(RagMetadataKeys.Content, view.Embedding.PayloadKeys);
        Assert.Null(view.Embedding.Vector);
        Assert.Equal("chunk 3 text", view.Text);
        Assert.Equal("Returns > Part 3", view.SectionPath);
        Assert.Equal((2, 2, 300, 350), (view.PageStart, view.PageEnd, view.CharStart, view.CharEnd));
        Assert.Equal(2, view.Previous!.Index);
        Assert.Equal("chunk 4 text", view.Next!.Excerpt);
        Assert.True(view.GraphAvailable);
        Assert.Equal(["Refund", "Returns window"], view.Entities.Select(entity => entity.Name).Order().ToArray());
        Assert.Equal(new[] { 2, 4, 7 }, view.Related.Select(related => related.Index).Order().ToArray());
        Assert.Equal(1, view.Related.Single(related => related.Index == 7).SharedEntities);
    }

    [Fact]
    public async Task TheVectorIsReturnedOnlyOnRequest()
    {
        var fixture = await SeedAsync();
        var service = fixture.Service();

        var without = await service.GetChunkAsync(Tenant, fixture.Document.Id, 3, 10, includeVector: false, Ct);
        var with = await service.GetChunkAsync(Tenant, fixture.Document.Id, 3, 10, includeVector: true, Ct);

        Assert.Null(without!.Embedding.Vector);
        Assert.Equal(new float[] { 1, 3, 0 }, with!.Embedding.Vector);
    }

    [Fact]
    public async Task ADocumentWithoutChunkIdsIsNotIndexed()
    {
        var fixture = await SeedAsync();
        fixture.Document = fixture.Document with { ChunkIds = [] };
        await fixture.Catalog.UpsertDocumentAsync(fixture.Document, Ct);
        var service = fixture.Service();

        var view = await service.GetDocumentGraphAsync(Tenant, fixture.Document.Id, 0, 50, 25, Ct);

        Assert.NotNull(view);
        Assert.False(view!.Document.Indexed);
        Assert.Equal(0, view.Chunks.Total);
        Assert.Empty(view.Chunks.Items);
        Assert.Null(await service.GetChunkAsync(Tenant, fixture.Document.Id, 0, 10, false, Ct));
    }

    [Fact]
    public async Task AMissingPointIsReportedNotFound()
    {
        var fixture = await SeedAsync();
        await fixture.Vectors.DeleteAsync(fixture.Collection.VectorStoreName, fixture.Document.ChunkIds[3], Ct);
        var service = fixture.Service();

        var chunk = await service.GetChunkAsync(Tenant, fixture.Document.Id, 3, 10, includeVector: true, Ct);
        var list = await service.GetDocumentGraphAsync(Tenant, fixture.Document.Id, 0, 50, 25, Ct);

        Assert.False(chunk!.Embedding.Found);
        Assert.Null(chunk.Embedding.Vector);
        Assert.Empty(chunk.Embedding.PayloadKeys);
        Assert.Equal("chunk 3 text", chunk.Text); // falls back to the graph chunk's content
        Assert.Equal(2, chunk.Previous!.Index);
        Assert.False(list!.Chunks.Items[3].Found);
        Assert.True(list.Chunks.Items[2].Found);
    }

    [Fact]
    public async Task WithoutAGraphStoreTheChunksStillComeFromTheVectorStore()
    {
        var fixture = await SeedAsync();
        foreach (var service in new[] { fixture.Service(withGraph: false), fixture.Service(new NotAnExplorer()) })
        {
            var list = await service.GetDocumentGraphAsync(Tenant, fixture.Document.Id, 0, 5, 25, Ct);
            var chunk = await service.GetChunkAsync(Tenant, fixture.Document.Id, 3, 10, false, Ct);
            var collection = await service.GetCollectionGraphAsync(Tenant, fixture.Collection.Id, 0, 25, Ct);

            Assert.False(list!.GraphAvailable);
            Assert.False(list.GraphIndexed);
            Assert.Equal(10, list.Chunks.Total);
            Assert.Equal(5, list.Chunks.Items.Count);
            Assert.Equal("chunk 0 text", list.Chunks.Items[0].Excerpt);
            Assert.All(list.Chunks.Items, item => Assert.Equal(0, item.EntityCount));
            Assert.Empty(list.Entities);
            Assert.False(chunk!.GraphAvailable);
            Assert.Equal("chunk 3 text", chunk.Text);
            Assert.Empty(chunk.Entities);
            Assert.Empty(chunk.Related);
            Assert.False(collection!.GraphAvailable);
            Assert.Null(collection.Summary);
            Assert.False(Assert.Single(collection.Documents.Items).GraphIndexed);
        }
    }

    [Fact]
    public async Task ADocumentTheGraphHasNoEntryForIsListedWithZeroEntities()
    {
        var fixture = await SeedAsync(graphIndexed: false);

        var view = await fixture.Service().GetDocumentGraphAsync(Tenant, fixture.Document.Id, 0, 50, 25, Ct);

        Assert.True(view!.GraphAvailable);
        Assert.False(view.GraphIndexed);
        Assert.Equal(10, view.Chunks.Items.Count);
        Assert.All(view.Chunks.Items, item => Assert.Equal(0, item.EntityCount));
    }

    [Fact]
    public async Task TheChunkListCarriesEntityCountsAndTheJoinKeys()
    {
        var fixture = await SeedAsync();

        var view = await fixture.Service().GetDocumentGraphAsync(Tenant, fixture.Document.Id, 2, 3, 25, Ct);

        Assert.True(view!.GraphIndexed);
        Assert.Equal(10, view.Chunks.Total);
        Assert.Equal(new[] { 2, 3, 4 }, view.Chunks.Items.Select(item => item.Index).ToArray());
        Assert.Equal(new[] { 1, 2, 1 }, view.Chunks.Items.Select(item => item.EntityCount).ToArray());
        Assert.Equal($"{fixture.Document.Id}-3", view.Chunks.Items[1].GraphChunkId);
        Assert.Equal(fixture.Document.ChunkIds[3], view.Chunks.Items[1].VectorPointId);
        Assert.Equal("Returns > Part 3", view.Chunks.Items[1].SectionPath);
        Assert.Equal("Returns window", view.Entities[0].Name);
        Assert.Equal(3, view.Entities[0].Mentions);
    }

    [Fact]
    public async Task ACollectionViewJoinsTheCatalogWithTheGraphCounts()
    {
        var fixture = await SeedAsync();
        var plain = new RagDocumentRecord(
            Guid.NewGuid(), Tenant, fixture.Collection.Id, "Not in the graph", string.Empty, [], 1, "x.md", "text/markdown", "body",
            RagDocumentStatus.Ready, ["p-0"], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        await fixture.Catalog.UpsertDocumentAsync(plain, Ct);

        var view = await fixture.Service().GetCollectionGraphAsync(Tenant, fixture.Collection.Id, 0, 25, Ct);

        Assert.True(view!.GraphAvailable);
        Assert.Equal("Help center", view.Collection.Name);
        Assert.Equal(new RagGraphSummary(1, 10, 2, 5), view.Summary);
        Assert.Equal(2, view.Documents.Total);
        var indexed = view.Documents.Items.Single(item => item.Id == fixture.Document.Id);
        Assert.True(indexed.GraphIndexed);
        Assert.Equal(2, indexed.EntityCount);
        Assert.Equal(10, indexed.ChunkCount);
        var other = view.Documents.Items.Single(item => item.Id == plain.Id);
        Assert.False(other.GraphIndexed);
        Assert.Equal(0, other.EntityCount);
    }

    [Fact]
    public async Task ACollectionViewPagesTheCatalogAndStillFindsTheCountsOfThePage()
    {
        var fixture = await SeedAsync();
        for (var index = 0; index < 4; index++)
        {
            await fixture.Catalog.UpsertDocumentAsync(
                new RagDocumentRecord(
                    Guid.NewGuid(), Tenant, fixture.Collection.Id, $"Extra {index}", string.Empty, [], 1, "x.md", "text/markdown", "body",
                    RagDocumentStatus.Ready, [], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                Ct);
        }

        var service = fixture.Service();
        var seen = new List<RagInspectedDocument>();
        for (var offset = 0; offset < 5; offset += 2)
        {
            var page = await service.GetCollectionGraphAsync(Tenant, fixture.Collection.Id, offset, 2, Ct);
            Assert.Equal(5, page!.Documents.Total);
            seen.AddRange(page.Documents.Items);
        }

        Assert.Equal(5, seen.Count);
        Assert.Equal(5, seen.Select(item => item.Id).Distinct().Count());
        Assert.True(seen.Single(item => item.Id == fixture.Document.Id).GraphIndexed);
    }

    [Fact]
    public async Task ExtractionEnabledFollowsTheRegisteredExtractor()
    {
        var fixture = await SeedAsync();

        var off = await fixture.Service().GetCollectionGraphAsync(Tenant, fixture.Collection.Id, 0, 25, Ct);
        var on = await fixture.Service(extractor: Mock.Of<IEntityExtractor>()).GetCollectionGraphAsync(Tenant, fixture.Collection.Id, 0, 25, Ct);

        Assert.False(off!.ExtractionEnabled);
        Assert.True(on!.ExtractionEnabled);
    }

    [Fact]
    public async Task AnotherTenantsCollectionDocumentAndChunkAreNotFound()
    {
        var fixture = await SeedAsync();
        var service = fixture.Service();

        Assert.Null(await service.GetCollectionGraphAsync("t2", fixture.Collection.Id, 0, 25, Ct));
        Assert.Null(await service.GetDocumentGraphAsync("t2", fixture.Document.Id, 0, 50, 25, Ct));
        Assert.Null(await service.GetChunkAsync("t2", fixture.Document.Id, 3, 10, false, Ct));
        Assert.Null(await service.GetChunkAsync(Tenant, fixture.Document.Id, 10, 10, false, Ct));
        Assert.Null(await service.GetChunkAsync(Tenant, fixture.Document.Id, -1, 10, false, Ct));
    }

    [Fact]
    public async Task SourcesResolveToTheCollectionAndThePointOfTheirChunk()
    {
        var fixture = await SeedAsync();
        var sources = new[]
        {
            new GraphEntitySource(fixture.Document.Id.ToString(), "Returns policy", $"{fixture.Document.Id}-3", 3, "x"),
            new GraphEntitySource(fixture.Document.Id.ToString(), "Returns policy", $"{fixture.Document.Id}-99", 99, "x"),
            new GraphEntitySource(Guid.NewGuid().ToString(), "Unknown", "c", 0, "x"),
            new GraphEntitySource(null, null, "c", 0, "x")
        };

        var links = await fixture.Service().ResolveSourcesAsync(Tenant, sources, Ct);
        var otherTenant = await fixture.Service().ResolveSourcesAsync("t2", sources, Ct);

        Assert.Equal(2, links.Count);
        var link = links[(fixture.Document.Id.ToString(), 3)];
        Assert.Equal(fixture.Collection.Id, link.CollectionId);
        Assert.Equal(fixture.Document.ChunkIds[3], link.VectorPointId);
        Assert.Null(links[(fixture.Document.Id.ToString(), 99)].VectorPointId);
        Assert.Empty(otherTenant);
    }

    [Fact]
    public async Task ACollectionViewAsksTheGraphForTheTotalsOnceAndForThePageCountsByIdInOneCall()
    {
        var fixture = await SeedAsync();
        var store = new Mock<IGraphDocumentStore>();
        var explorer = store.As<IGraphExplorer>();
        explorer.Setup(e => e.GetCollectionGraphAsync(Tenant, fixture.Collection.Id, 0, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GraphCollectionView(2, 5, 1, 10, []));
        explorer.Setup(e => e.GetDocumentCountsAsync(Tenant, fixture.Collection.Id, It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new GraphCollectionDocument(fixture.Document.Id, 10, 2)]);

        var view = await fixture.Service(store.Object).GetCollectionGraphAsync(Tenant, fixture.Collection.Id, 0, 25, Ct);

        Assert.Equal(new RagGraphSummary(1, 10, 2, 5), view!.Summary);
        Assert.Equal(2, view.Documents.Items.Single().EntityCount);
        explorer.Verify(e => e.GetCollectionGraphAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        explorer.Verify(
            e => e.GetDocumentCountsAsync(Tenant, fixture.Collection.Id, It.Is<IReadOnlyList<Guid>>(ids => ids.SequenceEqual(new[] { fixture.Document.Id })), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task AnEmptyPageDoesNotAskTheGraphForCounts()
    {
        var fixture = await SeedAsync();
        var store = new Mock<IGraphDocumentStore>();
        var explorer = store.As<IGraphExplorer>();
        explorer.Setup(e => e.GetCollectionGraphAsync(Tenant, fixture.Collection.Id, 0, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GraphCollectionView(0, 0, 1, 10, []));

        var view = await fixture.Service(store.Object).GetCollectionGraphAsync(Tenant, fixture.Collection.Id, 50, 25, Ct);

        Assert.Empty(view!.Documents.Items);
        explorer.Verify(e => e.GetDocumentCountsAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<IReadOnlyList<Guid>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheDefaultDocumentCountsPageThroughTheCollectionWhenAStoreHasNoLookupByIdAndLeavesUnknownDocumentsOut()
    {
        var graph = new InMemoryGraphDocumentStore();
        var collectionId = Guid.NewGuid();
        var ids = new List<Guid>();
        for (var index = 0; index < 3; index++)
        {
            var id = Guid.NewGuid();
            var document = new GraphDocument(id, Tenant, $"Doc {index}", "f.md", [new GraphChunk($"{id}-0", 0, $"text {index}", null, null, [Returns])])
            {
                CollectionId = collectionId
            };
            ids.Add(document.Id);
            await graph.IndexDocumentAsync(document, Ct);
        }

        IGraphExplorer explorer = graph;
        var counts = await explorer.GetDocumentCountsAsync(Tenant, collectionId, [ids[0], ids[2], Guid.NewGuid()], Ct);

        Assert.Equal(new[] { ids[0], ids[2] }.Order(), counts.Select(item => item.DocumentId).Order());
        Assert.All(counts, item => Assert.Equal(1, item.EntityCount));
    }
}
