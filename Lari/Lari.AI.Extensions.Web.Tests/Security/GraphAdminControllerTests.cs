using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Retrieval.Domain;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Runtime.Retrieval.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class GraphAdminControllerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Resolver(IGraphDocumentStore store) : IGraphStoreResolver
    {
        public ValueTask<IGraphStoreHandle> ResolveAsync(string tenantId, string capability, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IGraphStoreHandle>(new Handle(store));
    }

    private sealed class Handle(IGraphDocumentStore store) : IGraphStoreHandle
    {
        public IGraphDocumentStore DocumentStore => store;
        public IGraphRetrievalBackend RetrievalBackend => throw new NotSupportedException();
    }

    private static GraphAdminController Controller(IGraphStoreResolver? resolver, string tenant)
        => new(resolver)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, "admin"), .. TestAccess.Administrator(), new Claim(LariClaimTypes.TenantId, tenant)],
                        "test"))
                }
            }
        };

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static async Task<InMemoryGraphDocumentStore> SeededAsync()
    {
        var store = new InMemoryGraphDocumentStore();
        var ada = new GraphEntity("e-ada", "Ada", "Person", "ada");
        var acme = new GraphEntity("e-acme", "Acme", "Organization", "acme");
        var id = Guid.NewGuid();
        await store.IndexDocumentAsync(
            new GraphDocument(id, "t1", "Doc", "f.txt", [new GraphChunk($"{id}-0", 0, "Ada works at Acme", null, null, [ada, acme])]), Ct);
        var foreign = Guid.NewGuid();
        await store.IndexDocumentAsync(
            new GraphDocument(foreign, "t2", "Secret", "s.txt", [new GraphChunk($"{foreign}-0", 0, "Zed", null, null, [new GraphEntity("e-zed", "Zed", "Person", "zed")])]), Ct);
        return store;
    }

    [Fact]
    public void ControllerRequiresTheKnowledgePermission_AndIsUnderTheAdminRoute()
    {
        var authorize = typeof(GraphAdminController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.Equal(LariPermissions.KnowledgeManage, authorize?.Policy);
        Assert.Null(authorize?.Roles);
        Assert.Equal("api/admin/graph", typeof(GraphAdminController).GetCustomAttribute<RouteAttribute>()?.Template);
    }

    [Fact]
    public async Task Summary_CountsOnlyTheCallersTenant()
    {
        var store = await SeededAsync();

        var body = Body(await Controller(new Resolver(store), "t1").Summary(Ct));

        Assert.Equal(2, body.GetProperty("entities").GetInt32());
        Assert.Equal(1, body.GetProperty("documents").GetInt32());
    }

    [Fact]
    public async Task Search_NeverReturnsAnotherTenantsEntity_AndReportsHasMore()
    {
        var store = await SeededAsync();
        var t1 = Controller(new Resolver(store), "t1");

        var all = Body(await t1.Search(null, null, 1, 0, Ct));
        Assert.Single(all.GetProperty("items").EnumerateArray());
        Assert.True(all.GetProperty("hasMore").GetBoolean());
        Assert.Empty(Body(await t1.Search("zed", null, 25, 0, Ct)).GetProperty("items").EnumerateArray());
        Assert.Single(Body(await Controller(new Resolver(store), "t2").Search("zed", null, 25, 0, Ct)).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Entity_OfAnotherTenant_IsNotFound_AndOwnIsReturnedWithNeighbors()
    {
        var store = await SeededAsync();
        var t1 = Controller(new Resolver(store), "t1");

        Assert.IsType<NotFoundResult>(await t1.Entity("e-zed", Ct));
        var detail = Body(await t1.Entity("e-ada", Ct));
        Assert.Equal("Acme", detail.GetProperty("neighbors")[0].GetProperty("entity").GetProperty("name").GetString());
        Assert.Equal(1, detail.GetProperty("totalSources").GetInt32());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(101, 0)]
    [InlineData(10, -1)]
    [InlineData(10, 10_001)]
    public async Task Search_RejectsOutOfRangePaging(int limit, int offset)
        => Assert.IsType<BadRequestObjectResult>(await Controller(new Resolver(new InMemoryGraphDocumentStore()), "t1").Search(null, null, limit, offset, Ct));

    [Fact]
    public async Task Search_RejectsOversizedAndControlCharacterInput()
    {
        var c = Controller(new Resolver(new InMemoryGraphDocumentStore()), "t1");

        Assert.IsType<BadRequestObjectResult>(await c.Search(new string('a', GraphAdminController.MaxQueryLength + 1), null, 25, 0, Ct));
        Assert.IsType<BadRequestObjectResult>(await c.Search(null, new string('a', GraphAdminController.MaxTypeLength + 1), 25, 0, Ct));
        Assert.IsType<BadRequestObjectResult>(await c.Search("a\u0000b", null, 25, 0, Ct));
        Assert.IsType<BadRequestObjectResult>(await c.Entity(new string('a', GraphAdminController.MaxIdLength + 1), Ct));
        Assert.IsType<BadRequestObjectResult>(await c.Entity(" ", Ct));
    }

    [Fact]
    public async Task Endpoints_Answer501_WhenTheStoreCannotExplore_AndWhenNoStoreIsRegistered()
    {
        var noExplorer = Controller(new Resolver(new NullGraphDocumentStore()), "t1");
        var none = Controller(null, "t1");

        Assert.Equal(501, Assert.IsType<ObjectResult>(await noExplorer.Summary(Ct)).StatusCode);
        Assert.Equal(501, Assert.IsType<ObjectResult>(await noExplorer.Search(null, null, 25, 0, Ct)).StatusCode);
        Assert.Equal(501, Assert.IsType<ObjectResult>(await none.Entity("x", Ct)).StatusCode);
    }
}
