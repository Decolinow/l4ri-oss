using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Graph;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>The memory graph routes: the map from the audit store, the entities view, isolation between users, the read_all audit, jobs and the preview.</summary>
public sealed class MemoryGraphControllerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Fixture
    {
        public InMemoryMemoryAuditStore MemoryAudit { get; } = new();
        public InMemorySecurityAuditStore SecurityAudit { get; } = new();
        public InMemoryMemoryGraphStore Graph { get; } = new();
        public InMemoryMemoryGraphJobStore Jobs { get; } = new();
    }

    private static async Task<Fixture> CreateAsync()
    {
        var f = new Fixture();
        await f.MemoryAudit.RecordAsync(Write("m1", "u1", "I live in Lisbon", "general", ["travel"]), Ct);
        await f.MemoryAudit.RecordAsync(Write("m2", "u1", "I prefer tea", "preference", null), Ct);
        await f.MemoryAudit.RecordAsync(Write("m3", "u2", "secret of two", "general", null), Ct);

        await f.Graph.ReplaceMemoryGraphAsync(GraphWrite("u1", "m1", "Lisbon"), Ct);
        await f.Graph.ReplaceMemoryGraphAsync(GraphWrite("u2", "m3", "Porto"), Ct);
        return f;
    }

    private static MemoryAuditEntry Write(string id, string user, string text, string category, IReadOnlyList<string>? tags)
        => new(Guid.NewGuid(), "t", user, MemoryAuditAction.Write, text, DateTimeOffset.UtcNow)
        {
            MemoryId = id,
            Category = category,
            Tags = tags
        };

    private static MemoryGraphWrite GraphWrite(string user, string memoryId, string place)
    {
        var quote = new Evidence(place, 0, place.Length, GroundingKind.Exact);
        return new MemoryGraphWrite(
            "t",
            user,
            new MemoryGraphMemoryNode(memoryId, "general", 3, DateTimeOffset.UtcNow, null, null, null, null, [], place, "hash", "Done"),
            [new ExtractedEntity("e-" + place, place, "place", place.ToLowerInvariant(), [], quote, 0.9)],
            [],
            "mg-test",
            DateTimeOffset.UtcNow);
    }

    private static ControllerContext Context(string user, params string[] permissions)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(LariClaimTypes.TenantId, "t") };
        claims.AddRange(permissions.Select(permission => new Claim(LariClaimTypes.Permission, permission)));
        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
        };
    }

    private static MemoryGraphAdminController Admin(Fixture f, string user, params string[] permissions)
        => new(f.MemoryAudit, f.Graph, f.Jobs, extractor: null, recall: null, memory: null, audit: f.SecurityAudit)
        {
            ControllerContext = Context(user, permissions)
        };

    private static UserMemoryGraphController Self(Fixture f, string user, params string[] permissions)
        => new(f.MemoryAudit, f.Graph, memory: null, audit: f.SecurityAudit)
        {
            ControllerContext = Context(user, permissions)
        };

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web);

    private static async Task<IReadOnlyList<SecurityAuditEntry>> AuditAsync(Fixture f)
        => await f.SecurityAudit.ListAsync("t", null, 100, Ct);

    [Theory]
    [InlineData(100_000, false)]
    [InlineData(100_001, true)]
    public async Task TheUserAndJobListsCapTheOffset(int offset, bool refused)
    {
        var f = await CreateAsync();
        var admin = Admin(f, "boss", LariPermissions.KnowledgeManage, LariPermissions.MemoriesReadAll);

        Assert.Equal(refused, await admin.Users(null, 25, offset, Ct) is BadRequestObjectResult);
        Assert.Equal(refused, await admin.Jobs(null, null, 25, offset, false, Ct) is BadRequestObjectResult);
    }

    [Fact]
    public async Task Map_ShowsOnlyTheMemoriesOfTheCaller_WithoutAnyExtraction()
    {
        var f = await CreateAsync();

        var body = Body(await Self(f, "u1").Graph(new Lari.AI.Extensions.Web.MemoryGraph.MemoryGraphQuery(), Ct));

        Assert.Equal("map", body.GetProperty("mode").GetString());
        var ids = body.GetProperty("nodes").EnumerateArray().Select(node => node.GetProperty("id").GetString()).ToList();
        Assert.Contains("memory:m1", ids);
        Assert.Contains("memory:m2", ids);
        Assert.DoesNotContain("memory:m3", ids);
        Assert.Contains("tag:travel", ids);
        Assert.Contains("category:preference", ids);
        Assert.Equal(2, body.GetProperty("totals").GetProperty("memories").GetInt32());
        Assert.Empty(await AuditAsync(f));
    }

    [Fact]
    public async Task Entities_ShowTheCallersGraphAndNeverTheOthers()
    {
        var f = await CreateAsync();

        var body = Body(await Self(f, "u1").Graph(new() { Mode = "entities" }, Ct));

        var labels = body.GetProperty("nodes").EnumerateArray().Select(node => node.GetProperty("label").GetString()).ToList();
        Assert.Contains("Lisbon", labels);
        Assert.DoesNotContain("Porto", labels);
    }

    [Fact]
    public async Task Entities_WithoutAGraphStore_AreConflictAndTheMapStillWorks()
    {
        var f = await CreateAsync();
        var controller = new UserMemoryGraphController(f.MemoryAudit, stores: null, memory: null, audit: f.SecurityAudit)
        {
            ControllerContext = Context("u1")
        };

        var entities = Assert.IsAssignableFrom<ObjectResult>(await controller.Graph(new() { Mode = "entities" }, Ct));
        Assert.Equal(StatusCodes.Status409Conflict, entities.StatusCode);
        Assert.IsType<OkObjectResult>(await controller.Graph(new() { Mode = "map" }, Ct));
    }

    [Theory]
    [InlineData("bubbles", null, null)]
    [InlineData(null, 0, null)]
    [InlineData(null, 301, null)]
    [InlineData(null, null, 901)]
    public async Task BadParametersAreRejected(string? mode, int? maxNodes, int? maxEdges)
    {
        var f = await CreateAsync();

        var result = Assert.IsAssignableFrom<ObjectResult>(await Self(f, "u1").Graph(new() { Mode = mode, MaxNodes = maxNodes, MaxEdges = maxEdges }, Ct));

        Assert.Equal(StatusCodes.Status400BadRequest, result.StatusCode);
    }

    [Fact]
    public async Task AnotherUsersGraph_NeedsReadAll_AndIsAudited()
    {
        var f = await CreateAsync();

        var denied = Assert.IsAssignableFrom<ObjectResult>(await Self(f, "u1").Graph(new() { UserId = "u2" }, Ct));
        Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);
        Assert.Empty(await AuditAsync(f));

        var body = Body(await Self(f, "boss", LariPermissions.MemoriesReadAll).Graph(new() { UserId = "u2", Mode = "entities", Q = "porto" }, Ct));

        Assert.Contains("Porto", body.GetProperty("nodes").EnumerateArray().Select(node => node.GetProperty("label").GetString()));
        var entry = Assert.Single(await AuditAsync(f));
        Assert.Equal(SecurityAuditAction.MemoryGraphViewed, entry.Action);
        Assert.Equal("u2", entry.Identifier);
        Assert.Equal("boss", entry.UserId);
        Assert.DoesNotContain("porto", entry.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("q", entry.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManagingMemories_DoesNotGrantReadingAnotherUsersGraph()
    {
        var f = await CreateAsync();

        var denied = Assert.IsAssignableFrom<ObjectResult>(
            await Admin(f, "boss", LariPermissions.KnowledgeManage, LariPermissions.MemoriesManageAll).Graph(new() { UserId = "u2" }, Ct));

        Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Node_OfAnotherUser_IsNotFound_AndTheOwnersIsFound()
    {
        var f = await CreateAsync();
        var admin = Admin(f, "u1", LariPermissions.KnowledgeManage);
        var own = Body(await admin.Graph(new() { Mode = "entities" }, Ct));
        var nodeId = own.GetProperty("nodes").EnumerateArray()
            .First(node => node.GetProperty("kind").GetString() == "entity").GetProperty("id").GetString()!;

        Assert.IsType<OkObjectResult>(await admin.Node(nodeId, null, cancellationToken: Ct));
        Assert.IsType<NotFoundResult>(await Admin(f, "u2", LariPermissions.KnowledgeManage).Node(nodeId, null, cancellationToken: Ct));
    }

    [Fact]
    public async Task Memory_OfAnotherUser_IsNotFound_AndReadingItThroughReadAllIsAudited()
    {
        var f = await CreateAsync();

        Assert.IsType<NotFoundResult>(await Admin(f, "u2", LariPermissions.KnowledgeManage).Memory("m1", null, Ct));
        Assert.IsType<OkObjectResult>(await Admin(f, "u1", LariPermissions.KnowledgeManage).Memory("m1", null, Ct));

        var viaAdmin = Admin(f, "boss", LariPermissions.KnowledgeManage, LariPermissions.MemoriesReadAll);
        Assert.IsType<OkObjectResult>(await viaAdmin.Memory("m1", "u1", Ct));
        var entry = Assert.Single(await AuditAsync(f));
        Assert.Equal(SecurityAuditAction.MemoryGraphMemoryRead, entry.Action);
        Assert.Equal("m1", entry.Identifier);
    }

    [Fact]
    public async Task Users_NeedReadAll_AndAreAudited()
    {
        var f = await CreateAsync();

        var denied = Assert.IsAssignableFrom<ObjectResult>(await Admin(f, "u1", LariPermissions.KnowledgeManage).Users(null, 25, 0, Ct));
        Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);

        var body = Body(await Admin(f, "boss", LariPermissions.KnowledgeManage, LariPermissions.MemoriesReadAll).Users(null, 25, 0, Ct));
        Assert.Equal(2, body.GetProperty("items").GetArrayLength());
        Assert.Single(await AuditAsync(f));
    }

    private static MemoryGraphJob Job(string id, string user, MemoryGraphJobState state)
        => new(id, "t", user, "mem-" + id, "hash", "v1", state, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    [Fact]
    public async Task Jobs_AreScopedToTheCaller_AndRetryPutsFailedOnesBack()
    {
        var f = await CreateAsync();
        await f.Jobs.EnqueueAsync(Job("a", "u1", MemoryGraphJobState.Dead), Ct);
        await f.Jobs.EnqueueAsync(Job("b", "u2", MemoryGraphJobState.Dead), Ct);
        var admin = Admin(f, "u1", LariPermissions.KnowledgeManage);

        var own = Body(await admin.Jobs(null, "dead", 25, 0, false, Ct));
        Assert.Equal(1, own.GetProperty("items").GetArrayLength());
        var denied = Assert.IsAssignableFrom<ObjectResult>(await admin.Jobs(null, null, 25, 0, true, Ct));
        Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);

        // Naming the job of another user does not retry it without read_all.
        var retried = Body(await admin.Retry(new MemoryGraphAdminController.RetryRequest(["b"], null), Ct));
        Assert.Equal(0, retried.GetProperty("queued").GetInt32());
        retried = Body(await admin.Retry(new MemoryGraphAdminController.RetryRequest(null, null, All: true), Ct));
        Assert.Equal(1, retried.GetProperty("queued").GetInt32());
        Assert.Equal(MemoryGraphJobState.Pending, (await f.Jobs.GetAsync("t", "a", Ct))!.State);
        Assert.Equal(MemoryGraphJobState.Dead, (await f.Jobs.GetAsync("t", "b", Ct))!.State);
    }

    [Fact]
    public async Task Retry_WithoutIdsOrAll_IsRejected_AndTheTenantWideRetryNeedsReadAll()
    {
        var f = await CreateAsync();
        await f.Jobs.EnqueueAsync(Job("b", "u2", MemoryGraphJobState.Failed), Ct);

        var none = Assert.IsAssignableFrom<ObjectResult>(await Admin(f, "u1", LariPermissions.KnowledgeManage)
            .Retry(new MemoryGraphAdminController.RetryRequest(null, null), Ct));
        Assert.Equal(StatusCodes.Status400BadRequest, none.StatusCode);

        var boss = Admin(f, "boss", LariPermissions.KnowledgeManage, LariPermissions.MemoriesReadAll);
        var all = Body(await boss.Retry(new MemoryGraphAdminController.RetryRequest(null, null, All: true), Ct));
        Assert.Equal(1, all.GetProperty("queued").GetInt32());
        Assert.Contains(await AuditAsync(f), entry => entry.Action == SecurityAuditAction.MemoryGraphJobsRetried);
    }

    [Fact]
    public async Task Preview_WithTheExtractionOff_IsConflict_AndTooLongTextIsRejected()
    {
        var f = await CreateAsync();
        var off = Assert.IsAssignableFrom<ObjectResult>(await Admin(f, "u1", LariPermissions.KnowledgeManage)
            .Preview(new MemoryGraphAdminController.PreviewRequest("I live in Lisbon", null), Ct));
        Assert.Equal(StatusCodes.Status409Conflict, off.StatusCode);

        var extractor = new FixedExtractor();
        var on = new MemoryGraphAdminController(f.MemoryAudit, f.Graph, f.Jobs, extractor, null, null, f.SecurityAudit)
        {
            ControllerContext = Context("u1", LariPermissions.KnowledgeManage)
        };
        var tooLong = Assert.IsAssignableFrom<ObjectResult>(await on.Preview(
            new MemoryGraphAdminController.PreviewRequest(new string('a', MemoryGraphAdminController.PreviewMaxCharacters + 1), null), Ct));
        Assert.Equal(StatusCodes.Status400BadRequest, tooLong.StatusCode);

        var body = Body(await on.Preview(new MemoryGraphAdminController.PreviewRequest("I live in Lisbon", "en"), Ct));
        Assert.Equal("fixed/1", body.GetProperty("extractorVersion").GetString());
        // The model call is billed to the caller: the extractor ran inside an attribution scope.
        Assert.Equal("t", extractor.Seen?.TenantId);
        Assert.Equal("u1", extractor.Seen?.UserId);
        // The answer is explicit: a lowercase polarity, the labels of both ends and the evidence quote.
        var relation = body.GetProperty("relations")[0];
        Assert.Equal("negated", relation.GetProperty("polarity").GetString());
        Assert.Equal("user", relation.GetProperty("sourceLabel").GetString());
        Assert.Equal("Docker", relation.GetProperty("targetLabel").GetString());
        Assert.Equal("I do not use Docker", relation.GetProperty("quote").GetString());
        Assert.Equal("exact", body.GetProperty("entities")[0].GetProperty("grounding").GetString());
        // A dry run writes nothing: no job and no graph change.
        Assert.Empty(await f.Jobs.ListAsync("t", "u1", null, 10, 0, Ct));
    }

    [Fact]
    public async Task Status_ReportsTheSwitchesAndTheJobCounts_WithoutAnyUser()
    {
        var f = await CreateAsync();
        await f.Jobs.EnqueueAsync(Job("a", "u2", MemoryGraphJobState.Dead), Ct);

        var body = Body(await Admin(f, "u1", LariPermissions.KnowledgeManage).Status(Ct));

        Assert.False(body.GetProperty("extractionEnabled").GetBoolean());
        Assert.True(body.GetProperty("entitiesAvailable").GetBoolean());
        Assert.False(body.GetProperty("canReadOtherUsers").GetBoolean());
        Assert.Equal(1, body.GetProperty("jobs").GetProperty("Dead").GetInt32());
    }

    private sealed class NoopBackend : Lari.AI.Core.Memory.Ports.IMemoryBackend
    {
        public string BackendName => "noop";
        public Lari.AI.Core.Modules.Domain.ModuleCategory? RequiredCategory => null;
        public Task SaveAsync(UserMemory memory, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<MemorySearchResult>> SearchAsync(
            string tenantId, string userId, string query, string? sessionId, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<MemorySearchResult>>([]);
        public Task<bool> DeleteAsync(string tenantId, string userId, string memoryId, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
    }

    private sealed class FixedExtractor : IMemoryGraphExtractor
    {
        public string Version => "fixed/1";

        /// <summary>The attribution that was ambient when the extractor ran.</summary>
        public Lari.AI.Core.Billing.Domain.ModelCallAttribution? Seen { get; private set; }

        public Task<MemoryGraphExtraction> ExtractAsync(MemoryGraphExtractionRequest request, CancellationToken cancellationToken)
        {
            Seen = Lari.AI.Core.Billing.Domain.ModelCallUsageScope.Current;
            var quote = new Evidence("I do not use Docker", 0, 19, GroundingKind.Exact);
            return Task.FromResult(new MemoryGraphExtraction(
                [new ExtractedEntity("e1", "Docker", "technology", "docker", [], quote, 0.9)],
                [new ExtractedRelation("r1", "user", "uses", "e1", quote, 0.8, true, RelationPolarity.Negated)],
                new ExtractionStats()));
        }
    }

    [Fact]
    public async Task Export_HoldsTheCallersMemoriesAndGraph_AndAnotherUsersNeedsReadAllAndIsAudited()
    {
        var f = await CreateAsync();
        var service = new Lari.AI.Runtime.Memory.Application.CompositeMemoryService([new NoopBackend()], auditStore: f.MemoryAudit);

        UserMemoryGraphController For(string user, params string[] permissions)
            => new(f.MemoryAudit, f.Graph, service, f.SecurityAudit) { ControllerContext = Context(user, permissions) };

        var own = Body(await For("u1").Export(null, Ct));
        Assert.Equal(2, own.GetProperty("memories").GetArrayLength());
        Assert.Equal("Lisbon", own.GetProperty("graph")[0].GetProperty("entities")[0].GetProperty("name").GetString());
        Assert.Empty(await AuditAsync(f));

        var denied = Assert.IsAssignableFrom<ObjectResult>(await For("u1").Export("u2", Ct));
        Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);

        Assert.IsType<OkObjectResult>(await For("boss", LariPermissions.MemoriesReadAll).Export("u2", Ct));
        Assert.Equal(SecurityAuditAction.MemoryExported, Assert.Single(await AuditAsync(f)).Action);
    }
}
