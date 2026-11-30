using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Documents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.VectorStorage.InMemory.Storage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// The RAG inspection routes (<c>GET collections/{id}/graph</c>, <c>documents/{id}/graph</c>, <c>documents/{id}/chunks/{index}</c>)
/// through the controller with the real inspection service over the in-memory stores.
/// </summary>
public sealed class RagAdminControllerGraphTests
{
    private const string Tenant = "tenant-a";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class VectorResolver(IVectorStore store) : IVectorStoreResolver
    {
        public ValueTask<IVectorStore> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(store);
    }

    private sealed class GraphResolver(IGraphDocumentStore store) : IGraphStoreResolver
    {
        public ValueTask<IGraphStoreHandle> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IGraphStoreHandle>(new DefaultGraphStoreHandle(store, Mock.Of<IGraphRetrievalBackend>()));
    }

    private sealed class Seed
    {
        public required InMemoryRagCatalogStore Catalog { get; init; }
        public required InMemoryVectorStore Vectors { get; init; }
        public required InMemoryGraphDocumentStore Graph { get; init; }
        public required RagCollectionRecord Collection { get; init; }
        public required RagDocumentRecord Document { get; init; }
    }

    private static readonly GraphEntity Returns = new("e-returns", "Returns window", "Concept", "returns window");

    private static async Task<Seed> SeedAsync()
    {
        var catalog = new InMemoryRagCatalogStore();
        var vectors = new InMemoryVectorStore();
        var graph = new InMemoryGraphDocumentStore();
        var collection = new RagCollectionRecord
        {
            Id = Guid.NewGuid(), TenantId = Tenant, Name = "Help center", VectorStoreName = "ta-help", EmbeddingDimensions = 3,
            EmbeddingModuleName = "google-gemini", EmbeddingModel = "gemini-embedding-2"
        };
        await catalog.UpsertCollectionAsync(collection, Ct);
        await vectors.CreateCollectionAsync(collection.VectorStoreName, 3, VectorDistance.Cosine, Ct);

        var documentId = Guid.NewGuid();
        var ids = Enumerable.Range(0, 10).Select(_ => Guid.CreateVersion7().ToString()).ToList();
        var document = new RagDocumentRecord(
            documentId, Tenant, collection.Id, "Returns policy", string.Empty, [], 1, "returns.md", "text/markdown", "body",
            RagDocumentStatus.Ready, ids, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        await catalog.UpsertDocumentAsync(document, Ct);
        await vectors.UpsertAsync(
            collection.VectorStoreName,
            ids.Select((id, index) => new VectorRecord(
                id, new float[] { 1, index, 0 },
                new Dictionary<string, object>
                {
                    [RagMetadataKeys.Content] = $"chunk {index} text",
                    [RagMetadataKeys.ChunkIndex] = index,
                    [RagMetadataKeys.SectionPath] = "Returns > Window"
                })),
            Ct);
        await graph.IndexDocumentAsync(
            new GraphDocument(
                documentId, Tenant, "Returns policy", "returns.md",
                Enumerable.Range(0, 10).Select(index => new GraphChunk(
                    $"{documentId}-{index}", index, $"chunk {index} text", null, null,
                    index is 2 or 3 or 4 ? [Returns] : [])).ToList())
            { CollectionId = collection.Id },
            Ct);
        return new Seed { Catalog = catalog, Vectors = vectors, Graph = graph, Collection = collection, Document = document };
    }

    private static RagAdminController CreateController(Seed seed, string tenant = Tenant, bool withGraph = true)
    {
        var inspection = new RagInspectionService(
            seed.Catalog, new VectorResolver(seed.Vectors), withGraph ? new GraphResolver(seed.Graph) : null);
        var controller = new RagAdminController(
            seed.Catalog,
            Mock.Of<IRagManagementService>(),
            Mock.Of<IDocumentContentExtractor>(),
            Mock.Of<IImportDocumentsService>(),
            Mock.Of<IRagImportSettingsStore>(),
            Mock.Of<IRagDocumentPreviewService>(),
            Mock.Of<IRagPolicyStore>(),
            inspection);
        var identity = new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, tenant)], "test");
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } };
        return controller;
    }

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task TheDocumentGraphListsTenChunks()
    {
        var seed = await SeedAsync();

        var body = Body(await CreateController(seed).DocumentGraph(seed.Document.Id, cancellationToken: Ct));

        Assert.True(body.GetProperty("graphAvailable").GetBoolean());
        Assert.Equal(10, body.GetProperty("chunks").GetProperty("total").GetInt32());
        Assert.Equal(10, body.GetProperty("chunks").GetProperty("items").GetArrayLength());
        var third = body.GetProperty("chunks").GetProperty("items")[3];
        Assert.Equal(seed.Document.ChunkIds[3], third.GetProperty("vectorPointId").GetString());
        Assert.Equal($"{seed.Document.Id}-3", third.GetProperty("graphChunkId").GetString());
        Assert.Equal(1, third.GetProperty("entityCount").GetInt32());
        Assert.Equal("Returns window", body.GetProperty("entities")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task ChunkThreeShowsItsEmbeddingRecordEntitiesAndNeighbours()
    {
        var seed = await SeedAsync();

        var body = Body(await CreateController(seed).Chunk(seed.Document.Id, 3, cancellationToken: Ct));

        var embedding = body.GetProperty("embedding");
        Assert.Equal(seed.Document.ChunkIds[3], embedding.GetProperty("pointId").GetString());
        Assert.Equal(3, embedding.GetProperty("dimensions").GetInt32());
        Assert.Equal("gemini-embedding-2", embedding.GetProperty("embeddingModel").GetString());
        Assert.Equal("google-gemini", embedding.GetProperty("embeddingModuleName").GetString());
        Assert.True(embedding.GetProperty("found").GetBoolean());
        Assert.Equal(JsonValueKind.Null, embedding.GetProperty("vector").ValueKind);
        Assert.Equal("Returns window", body.GetProperty("entities")[0].GetProperty("name").GetString());
        Assert.Equal(2, body.GetProperty("previous").GetProperty("index").GetInt32());
        Assert.Equal(4, body.GetProperty("next").GetProperty("index").GetInt32());
        Assert.Equal("chunk 3 text", body.GetProperty("text").GetString());
    }

    [Fact]
    public async Task TheVectorIsReturnedOnlyOnRequest()
    {
        var seed = await SeedAsync();
        var controller = CreateController(seed);

        var with = Body(await controller.Chunk(seed.Document.Id, 3, includeVector: true, cancellationToken: Ct));

        Assert.Equal(3, with.GetProperty("embedding").GetProperty("vector").GetArrayLength());
    }

    [Fact]
    public async Task ACollectionWithoutAGraphStoreAnswers200WithGraphAvailableFalse()
    {
        var seed = await SeedAsync();

        var body = Body(await CreateController(seed, withGraph: false).CollectionGraph(seed.Collection.Id, cancellationToken: Ct));

        Assert.False(body.GetProperty("graphAvailable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("summary").ValueKind);
        Assert.Equal(1, body.GetProperty("documents").GetProperty("total").GetInt32());
        Assert.Equal("Help center", body.GetProperty("collection").GetProperty("name").GetString());
    }

    [Fact]
    public async Task AnotherTenantsDocumentAndAnIndexOutOfRangeAnswerNotFound()
    {
        var seed = await SeedAsync();

        Assert.IsType<NotFoundResult>(await CreateController(seed, "tenant-b").DocumentGraph(seed.Document.Id, cancellationToken: Ct));
        Assert.IsType<NotFoundResult>(await CreateController(seed, "tenant-b").Chunk(seed.Document.Id, 3, cancellationToken: Ct));
        Assert.IsType<NotFoundResult>(await CreateController(seed, "tenant-b").CollectionGraph(seed.Collection.Id, cancellationToken: Ct));
        Assert.IsType<NotFoundResult>(await CreateController(seed).Chunk(seed.Document.Id, 10, cancellationToken: Ct));
        Assert.IsType<NotFoundResult>(await CreateController(seed).DocumentGraph(Guid.NewGuid(), cancellationToken: Ct));
    }

    [Fact]
    public async Task LimitsOutsideTheirRangeAnswerBadRequest()
    {
        var seed = await SeedAsync();
        var controller = CreateController(seed);
        var id = seed.Document.Id;

        Assert.IsType<BadRequestObjectResult>(await controller.CollectionGraph(seed.Collection.Id, limit: 0, cancellationToken: Ct));
        Assert.IsType<BadRequestObjectResult>(await controller.CollectionGraph(seed.Collection.Id, limit: 101, cancellationToken: Ct));
        Assert.IsType<BadRequestObjectResult>(await controller.CollectionGraph(seed.Collection.Id, offset: -1, cancellationToken: Ct));
        Assert.IsType<BadRequestObjectResult>(await controller.DocumentGraph(id, chunkLimit: 101, cancellationToken: Ct));
        Assert.IsType<BadRequestObjectResult>(await controller.DocumentGraph(id, entityLimit: 51, cancellationToken: Ct));
        Assert.IsType<BadRequestObjectResult>(await controller.DocumentGraph(id, chunkOffset: -1, cancellationToken: Ct));
        Assert.IsType<BadRequestObjectResult>(await controller.Chunk(id, 3, neighborLimit: 26, cancellationToken: Ct));
        Assert.IsType<BadRequestObjectResult>(await controller.Chunk(id, 3, neighborLimit: 0, cancellationToken: Ct));
    }

    [Fact]
    public void TheRoutesRequireTheKnowledgePermissionAndHaveTheDocumentedTemplates()
    {
        var authorize = Assert.Single(typeof(RagAdminController).GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Cast<AuthorizeAttribute>());
        Assert.Equal(LariPermissions.KnowledgeManage, authorize.Policy);
        Assert.Null(authorize.Roles);
        string Template(string method) => ((HttpGetAttribute)typeof(RagAdminController).GetMethod(method)!
            .GetCustomAttributes(typeof(HttpGetAttribute), inherit: true).Single()).Template!;
        Assert.Equal("collections/{collectionId:guid}/graph", Template(nameof(RagAdminController.CollectionGraph)));
        Assert.Equal("documents/{documentId:guid}/graph", Template(nameof(RagAdminController.DocumentGraph)));
        Assert.Equal("documents/{documentId:guid}/chunks/{chunkIndex:int}", Template(nameof(RagAdminController.Chunk)));
    }
}
