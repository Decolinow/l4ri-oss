using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Lari.AI.Runtime.Retrieval.Infrastructure.InMemory;
using Lari.AI.VectorStorage.InMemory.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class GraphAdminControllerTests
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

    [Fact]
    public async Task EntitySourcesCarryTheLinks()
    {
        var catalog = new InMemoryRagCatalogStore();
        var graph = new InMemoryGraphDocumentStore();
        var collectionId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var orphanId = Guid.NewGuid();
        var pointIds = new[] { "p-0", "p-1" };
        await catalog.UpsertDocumentAsync(
            new RagDocumentRecord(
                documentId, Tenant, collectionId, "Returns policy", string.Empty, [], 1, "r.md", "text/markdown", "body",
                RagDocumentStatus.Ready, pointIds, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
            Ct);
        var entity = new GraphEntity("e-1", "Returns window", "Concept", "returns window");
        await graph.IndexDocumentAsync(
            new GraphDocument(documentId, Tenant, "Returns policy", "r.md",
                [new GraphChunk($"{documentId}-1", 1, "second chunk", null, null, [entity])]),
            Ct);
        // A graph document the catalog does not know (a source without a link).
        await graph.IndexDocumentAsync(
            new GraphDocument(orphanId, Tenant, "Orphan", "o.md",
                [new GraphChunk($"{orphanId}-0", 0, "orphan chunk", null, null, [entity])]),
            Ct);
        var inspection = new RagInspectionService(catalog, new VectorResolver(new InMemoryVectorStore()), new GraphResolver(graph));
        var controller = new GraphAdminController(new GraphResolver(graph), inspection)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, Tenant)], "test"))
                }
            }
        };

        var result = await controller.Entity("e-1", Ct);

        var body = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var sources = body.GetProperty("sources").EnumerateArray().ToList();
        Assert.Equal(2, sources.Count);
        var linked = sources.Single(source => source.GetProperty("documentId").GetString() == documentId.ToString());
        Assert.Equal(collectionId, linked.GetProperty("collectionId").GetGuid());
        Assert.Equal("p-1", linked.GetProperty("vectorPointId").GetString());
        Assert.Equal(1, linked.GetProperty("chunkIndex").GetInt32());
        var orphan = sources.Single(source => source.GetProperty("documentId").GetString() == orphanId.ToString());
        Assert.Equal(JsonValueKind.Null, orphan.GetProperty("collectionId").ValueKind);
        Assert.Equal(JsonValueKind.Null, orphan.GetProperty("vectorPointId").ValueKind);
        Assert.Equal(2, body.GetProperty("totalSources").GetInt32());
    }
}
