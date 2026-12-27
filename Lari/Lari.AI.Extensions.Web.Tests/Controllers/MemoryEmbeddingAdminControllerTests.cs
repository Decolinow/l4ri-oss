using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Extensions.Web.MemoryGraph;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Vector;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// The embedding administration routes (<c>/api/admin/memory/embedding</c>): status, starting a re-embedding or backfill, cancel, the job
/// list and the requeue. Tenant and caller come from the principal; every change is audited; no memory text is ever returned.
/// </summary>
public sealed class MemoryEmbeddingAdminControllerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class FakeEmbeddingFactory(string moduleName) : IEmbeddingGeneratorFactory
    {
        public string ModuleName => moduleName;

        public IEmbeddingGenerator<string, Embedding<float>> CreateGenerator(string module, IReadOnlyDictionary<string, string> config)
            => throw new NotSupportedException();
    }

    private sealed class Fixture
    {
        public InMemoryMemoryPolicyStore Policies { get; } = new();
        public InMemorySecurityAuditStore Audit { get; } = new();
        public InMemoryMemoryEmbeddingStateStore States { get; } = new();
        public InMemoryMemoryVectorJobStore Jobs { get; } = new();
        public MemoryEmbeddingProfileResolver Resolver { get; }
        public MemoryEmbeddingReindexAdmin Admin { get; }
        public Mock<IModuleRegistry> Registry { get; } = new();
        public Mock<IModuleEnablementStore> Enablement { get; } = new();
        public bool VectorTierEnabled { get; set; } = true;
        private readonly IServiceProvider _services;

        public Fixture(int hostDimensions = 4)
        {
            Resolver = new MemoryEmbeddingProfileResolver(States, Policies, hostDimensions);
            Admin = new MemoryEmbeddingReindexAdmin(
                States, Jobs, Policies, Resolver, new MemoryEmbeddingChangeGuard(Policies, States, Resolver));
            Registry.Setup(r => r.ListRegistered()).Returns(
            [
                new ModuleDescriptor("openai", ModuleCategory.ModelProvider, "OpenAI"),
                new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
            ]);
            Enablement
                .Setup(store => store.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string tenant, string module, CancellationToken _) => new ModuleEnablementRecord(
                    tenant, module, module == "openai" || (module == "qdrant" && VectorTierEnabled), DateTimeOffset.UtcNow, "test"));
            _services = new ServiceCollection().AddSingleton<IEmbeddingGeneratorFactory>(new FakeEmbeddingFactory("openai")).BuildServiceProvider();
        }

        public MemoryEmbeddingAdminController For(string tenant, string user = "admin-1", bool readAll = true)
        {
            var claims = new List<Claim> { new(LariClaimTypes.TenantId, tenant), new(ClaimTypes.NameIdentifier, user) };
            if (readAll)
            {
                claims.Add(new Claim(LariClaimTypes.Permission, LariPermissions.MemoriesReadAll));
            }

            return new(Admin, Jobs, Registry.Object, Enablement.Object, Audit)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
                        RequestServices = _services
                    }
                }
            };
        }

        public Task RecordProfileAsync(string tenant, int dimensions = 4)
            => States.UpsertAsync(new MemoryEmbeddingState(tenant, new MemoryEmbeddingProfile(null, null, dimensions, 0), null, DateTimeOffset.UtcNow)).AsTask();

        public async Task AddJobAsync(string tenant, string id, MemoryVectorJobState state, int generation = 0, string? errorCode = null)
        {
            var now = DateTimeOffset.UtcNow;
            await Jobs.EnqueueAsync(
                new MemoryVectorJob(MemoryVectorJob.BuildId(tenant, id, generation), tenant, "user-1", id, generation, MemoryVectorJobKind.Write, state, 1, now, now, now)
                {
                    ErrorCode = errorCode,
                    Reason = "provider_error"
                },
                Ct);
        }
    }

    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, Web);

    private static JsonElement Ok(IActionResult result) => Json(Assert.IsType<OkObjectResult>(result).Value);

    private static (int Status, JsonElement Body) Result(IActionResult result)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        return (objectResult.StatusCode ?? 0, Json(objectResult.Value));
    }

    private static async Task<IReadOnlyList<SecurityAuditEntry>> AuditAsync(Fixture f, string tenant)
        => await f.Audit.ListAsync(tenant, null, 100, Ct);

    // ---- the contract of the controller ------------------------------------------------------------------------------

    [Fact]
    public void TheRoutes_AreTenantScoped_AndNeedTheKnowledgeManagePermission()
    {
        var type = typeof(MemoryEmbeddingAdminController);

        Assert.Equal("api/admin/memory/embedding", type.GetCustomAttribute<RouteAttribute>()!.Template);
        Assert.Equal(LariPermissions.KnowledgeManage, type.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.NotNull(type.GetCustomAttribute<RequireTenantClaimAttribute>());
        var routes = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(method => method.GetCustomAttributes<HttpMethodAttribute>().Select(attribute => $"{attribute.HttpMethods.Single()} {attribute.Template}"))
            .Order()
            .ToArray();
        Assert.Equal(["GET jobs", "GET status", "POST jobs/requeue", "POST reindex", "POST reindex/cancel"], routes);
    }

    // ---- status --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheStatus_OfATenantThatWroteNoVector_HasNoActiveProfileAndNoRun()
    {
        var f = new Fixture(hostDimensions: 4);

        var body = Ok(await f.For("t1").Status(Ct));

        Assert.Equal(JsonValueKind.Null, body.GetProperty("active").ValueKind);
        Assert.Equal("host", body.GetProperty("effective").GetProperty("source").GetString());
        Assert.Equal(4, body.GetProperty("effective").GetProperty("dimensions").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("run").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("progress").ValueKind);
        Assert.False(body.GetProperty("hasVectorData").GetBoolean());
        Assert.Equal(0, body.GetProperty("queue").GetProperty("pending").GetInt32());
        Assert.Equal(7, body.GetProperty("queue").GetProperty("deadRetentionDays").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("queue").GetProperty("oldestPendingAgeSeconds").ValueKind);
    }

    [Fact]
    public async Task TheStatus_WarnsWhenTheHostDefaultMovedUnderTheRecordedProfile()
    {
        var f = new Fixture(hostDimensions: 8);
        await f.RecordProfileAsync("t1", dimensions: 4);

        var body = Ok(await f.For("t1").Status(Ct));

        Assert.Equal(4, body.GetProperty("active").GetProperty("dimensions").GetInt32());
        Assert.True(body.GetProperty("hostDefaultChanged").GetBoolean());
        Assert.Contains("host default", body.GetProperty("hostDefaultWarning").GetString());
        Assert.Equal(8, body.GetProperty("pending").GetProperty("dimensions").GetInt32());
    }

    [Fact]
    public async Task TheStatus_ReportsTheRunProgressAndTheQueue()
    {
        var f = new Fixture();
        await f.RecordProfileAsync("t1");
        var controller = f.For("t1");
        await controller.Reindex(new MemoryEmbeddingAdminController.StartRequest("reindex", new MemoryEmbeddingPolicyRequest(Dimensions: 8)), Ct);
        await f.AddJobAsync("t1", "a", MemoryVectorJobState.Pending, generation: 1);
        await f.AddJobAsync("t1", "b", MemoryVectorJobState.Dead, generation: 1, errorCode: "dimension_mismatch");
        await f.AddJobAsync("t2", "z", MemoryVectorJobState.Dead, generation: 1, errorCode: "provider_error");

        var body = Ok(await controller.Status(Ct));

        var run = body.GetProperty("run");
        Assert.Equal("reindex", run.GetProperty("mode").GetString());
        Assert.Equal("Pending", run.GetProperty("state").GetString());
        Assert.Equal("admin-1", run.GetProperty("startedBy").GetString());
        Assert.Equal(1, run.GetProperty("target").GetProperty("generation").GetInt32());
        Assert.Equal(8, run.GetProperty("target").GetProperty("dimensions").GetInt32());
        var progress = body.GetProperty("progress");
        Assert.Equal(1, progress.GetProperty("pending").GetInt32());
        Assert.Equal(1, progress.GetProperty("dead").GetInt32());
        var queue = body.GetProperty("queue");
        Assert.Equal(1, queue.GetProperty("pending").GetInt32());
        Assert.Equal(1, queue.GetProperty("dead").GetInt32());
        Assert.True(queue.GetProperty("oldestPendingAgeSeconds").GetDouble() >= 0);
    }

    // ---- start ------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("restart")]
    [InlineData("1")]
    public async Task StartingWithoutAKnownMode_Is400(string? mode)
    {
        var f = new Fixture();

        var rejected = Result(await f.For("t1").Reindex(new MemoryEmbeddingAdminController.StartRequest(mode), Ct));

        Assert.Equal(StatusCodes.Status400BadRequest, rejected.Status);
        Assert.Equal("invalid_mode", rejected.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AReindex_WithAnEmbedding_Starts_Returns202_SavesThePolicy_AndIsAudited()
    {
        var f = new Fixture();
        await f.RecordProfileAsync("t1");

        var started = Result(await f.For("t1").Reindex(
            new MemoryEmbeddingAdminController.StartRequest("Reindex", new MemoryEmbeddingPolicyRequest("OpenAI", "text-embedding-3-small", 1536)), Ct));

        Assert.Equal(StatusCodes.Status202Accepted, started.Status);
        Assert.Equal("Pending", started.Body.GetProperty("state").GetString());
        Assert.Equal("openai", started.Body.GetProperty("target").GetProperty("module").GetString());
        Assert.Equal(1, started.Body.GetProperty("target").GetProperty("generation").GetInt32());
        Assert.Equal(1536, (await f.Policies.GetAsync("t1", Ct)).Embedding!.Dimensions);
        var entry = Assert.Single(await AuditAsync(f, "t1"), item => item.Action == SecurityAuditAction.MemoryEmbeddingReindexStarted);
        Assert.Equal(started.Body.GetProperty("id").GetString(), entry.Identifier);
        Assert.Equal("admin-1", entry.UserId);
        Assert.DoesNotContain("content", entry.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AReindex_WithoutAnEmbedding_StartsFromTheSavedPolicy()
    {
        var f = new Fixture();
        await f.RecordProfileAsync("t1");
        await f.Policies.UpsertAsync(
            Lari.AI.Core.Memory.Domain.MemoryGovernancePolicy.CreateDefault("t1") with { Embedding = new MemoryEmbeddingPolicy(Dimensions: 16) }, Ct);

        var started = Result(await f.For("t1").Reindex(new MemoryEmbeddingAdminController.StartRequest("reindex"), Ct));

        Assert.Equal(StatusCodes.Status202Accepted, started.Status);
        Assert.Equal(16, started.Body.GetProperty("target").GetProperty("dimensions").GetInt32());
    }

    [Fact]
    public async Task AReindex_ToTheEmbeddingInUse_Is400_NothingToReindex_AndNothingIsAudited()
    {
        var f = new Fixture();
        await f.RecordProfileAsync("t1");

        var same = Result(await f.For("t1").Reindex(new MemoryEmbeddingAdminController.StartRequest("reindex"), Ct));
        var none = Result(await f.For("t2").Reindex(new MemoryEmbeddingAdminController.StartRequest("reindex", new MemoryEmbeddingPolicyRequest(Dimensions: 8)), Ct));

        Assert.Equal(StatusCodes.Status400BadRequest, same.Status);
        Assert.Equal("nothing_to_reindex", same.Body.GetProperty("code").GetString());
        Assert.Equal("nothing_to_reindex", none.Body.GetProperty("code").GetString());
        Assert.Empty(await AuditAsync(f, "t1"));
    }

    [Fact]
    public async Task AReindex_WithABadEmbedding_Is400WithTheValidatorsCode()
    {
        var f = new Fixture();
        await f.RecordProfileAsync("t1");

        var unknown = Result(await f.For("t1").Reindex(new MemoryEmbeddingAdminController.StartRequest("reindex", new MemoryEmbeddingPolicyRequest("nope")), Ct));
        var dimensions = Result(await f.For("t1").Reindex(new MemoryEmbeddingAdminController.StartRequest("reindex", new MemoryEmbeddingPolicyRequest(Dimensions: 0)), Ct));

        Assert.Equal("unknown_embedding_module", unknown.Body.GetProperty("code").GetString());
        Assert.Equal("invalid_dimensions", dimensions.Body.GetProperty("code").GetString());
        Assert.Null((await f.States.GetAsync("t1", Ct))!.Run);
    }

    [Fact]
    public async Task ASecondStart_WhileARunIsActive_Is409()
    {
        var f = new Fixture();
        await f.RecordProfileAsync("t1");
        var controller = f.For("t1");
        await controller.Reindex(new MemoryEmbeddingAdminController.StartRequest("reindex", new MemoryEmbeddingPolicyRequest(Dimensions: 8)), Ct);

        var second = Result(await controller.Reindex(new MemoryEmbeddingAdminController.StartRequest("reindex", new MemoryEmbeddingPolicyRequest(Dimensions: 16)), Ct));
        var backfill = Result(await controller.Reindex(new MemoryEmbeddingAdminController.StartRequest("backfill"), Ct));

        Assert.Equal(StatusCodes.Status409Conflict, second.Status);
        Assert.Equal("reindex_already_running", second.Body.GetProperty("code").GetString());
        Assert.Equal("reindex_already_running", backfill.Body.GetProperty("code").GetString());
        Assert.Equal(8, (await f.Policies.GetAsync("t1", Ct)).Embedding!.Dimensions);
    }

    [Fact]
    public async Task ABackfill_StartsWithTheActiveVectorTier_AndIsRefusedWithoutOne_OrWithAnEmbedding()
    {
        var f = new Fixture();
        await f.RecordProfileAsync("t1");

        var withEmbedding = Result(await f.For("t1").Reindex(new MemoryEmbeddingAdminController.StartRequest("backfill", new MemoryEmbeddingPolicyRequest(Dimensions: 8)), Ct));
        Assert.Equal("embedding_not_allowed", withEmbedding.Body.GetProperty("code").GetString());

        f.VectorTierEnabled = false;
        var inactive = Result(await f.For("t1").Reindex(new MemoryEmbeddingAdminController.StartRequest("backfill"), Ct));
        Assert.Equal(StatusCodes.Status409Conflict, inactive.Status);
        Assert.Equal("vector_tier_inactive", inactive.Body.GetProperty("code").GetString());

        f.VectorTierEnabled = true;
        var started = Result(await f.For("t1").Reindex(new MemoryEmbeddingAdminController.StartRequest("backfill"), Ct));
        Assert.Equal(StatusCodes.Status202Accepted, started.Status);
        Assert.Equal("backfill", started.Body.GetProperty("mode").GetString());
        Assert.Equal(0, started.Body.GetProperty("target").GetProperty("generation").GetInt32());
    }

    // ---- cancel -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Cancel_WithoutARun_Is409_AndWithOneMarksItAndIsAudited()
    {
        var f = new Fixture();
        await f.RecordProfileAsync("t1");
        var none = Result(await f.For("t1").Cancel(Ct));
        Assert.Equal(StatusCodes.Status409Conflict, none.Status);
        Assert.Equal("no_active_run", none.Body.GetProperty("code").GetString());

        await f.For("t1").Reindex(new MemoryEmbeddingAdminController.StartRequest("reindex", new MemoryEmbeddingPolicyRequest(Dimensions: 8)), Ct);
        var cancelled = Ok(await f.For("t1").Cancel(Ct));

        Assert.True(cancelled.GetProperty("cancelRequested").GetBoolean());
        Assert.Contains(await AuditAsync(f, "t1"), entry => entry.Action == SecurityAuditAction.MemoryEmbeddingReindexCancelled && entry.Identifier == cancelled.GetProperty("id").GetString());
    }

    [Fact]
    public async Task TheRoutes_NeverTouchTheRunOfAnotherTenant()
    {
        var f = new Fixture();
        await f.RecordProfileAsync("t1");
        await f.For("t1").Reindex(new MemoryEmbeddingAdminController.StartRequest("reindex", new MemoryEmbeddingPolicyRequest(Dimensions: 8)), Ct);
        await f.AddJobAsync("t1", "a", MemoryVectorJobState.Dead, generation: 1, errorCode: "provider_error");

        var otherStatus = Ok(await f.For("t2").Status(Ct));
        var otherCancel = Result(await f.For("t2").Cancel(Ct));
        var otherJobs = Ok(await f.For("t2").Jobs(null, null, 25, 0, Ct));
        var otherRequeue = Ok(await f.For("t2").Requeue(new MemoryEmbeddingAdminController.RequeueRequest(["t1|a|g1"]), Ct));

        Assert.Equal(JsonValueKind.Null, otherStatus.GetProperty("run").ValueKind);
        Assert.Equal(StatusCodes.Status409Conflict, otherCancel.Status);
        Assert.Empty(otherJobs.GetProperty("items").EnumerateArray());
        Assert.Equal(0, otherRequeue.GetProperty("queued").GetInt32());
        Assert.False((await f.States.GetAsync("t1", Ct))!.Run!.CancelRequested);
        Assert.Equal(MemoryVectorJobState.Dead, (await f.Jobs.GetAsync("t1", "t1|a|g1", Ct))!.State);
    }

    // ---- jobs ---------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheJobList_FiltersByStateAndGeneration_ReturnsCodesOnly_AndPages()
    {
        var f = new Fixture();
        await f.AddJobAsync("t1", "a", MemoryVectorJobState.Dead, errorCode: "dimension_mismatch");
        await f.AddJobAsync("t1", "b", MemoryVectorJobState.Failed, errorCode: "provider_error");
        await f.AddJobAsync("t1", "c", MemoryVectorJobState.Pending, generation: 1);
        var controller = f.For("t1");

        var dead = Ok(await controller.Jobs("dead", null, 25, 0, Ct)).GetProperty("items");
        var both = Ok(await controller.Jobs("Dead, failed", null, 25, 0, Ct)).GetProperty("items");
        var generationOne = Ok(await controller.Jobs(null, 1, 25, 0, Ct)).GetProperty("items");
        var paged = Ok(await controller.Jobs(null, null, 2, 2, Ct));

        var job = Assert.Single(dead.EnumerateArray());
        Assert.Equal("dimension_mismatch", job.GetProperty("errorCode").GetString());
        Assert.Equal("Dead", job.GetProperty("state").GetString());
        Assert.Equal("a", job.GetProperty("memoryId").GetString());
        Assert.Equal(2, both.GetArrayLength());
        Assert.Equal("c", Assert.Single(generationOne.EnumerateArray()).GetProperty("memoryId").GetString());
        Assert.Equal(1, paged.GetProperty("items").GetArrayLength());
        // Identifiers, states and codes only: no memory text of any kind.
        var names = job.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("content", names);
        Assert.DoesNotContain("text", names);
    }

    [Theory]
    [InlineData("bogus", 25, 0, null)]
    [InlineData("1", 25, 0, null)]
    [InlineData(null, 0, 0, null)]
    [InlineData(null, 101, 0, null)]
    [InlineData(null, 25, -1, null)]
    [InlineData(null, 25, 100_001, null)]
    [InlineData(null, 25, 0, -1)]
    public async Task TheJobList_RefusesBadParameters(string? state, int limit, int offset, int? generation)
    {
        var f = new Fixture();

        var rejected = Result(await f.For("t1").Jobs(state, generation, limit, offset, Ct));

        Assert.Equal(StatusCodes.Status400BadRequest, rejected.Status);
    }

    // ---- requeue ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Requeue_PutsTheFailedAndDeadJobsOfTheTenantBack_AndIsAudited()
    {
        var f = new Fixture();
        await f.AddJobAsync("t1", "a", MemoryVectorJobState.Dead, errorCode: "provider_error");
        await f.AddJobAsync("t1", "b", MemoryVectorJobState.Failed, errorCode: "provider_error");
        await f.AddJobAsync("t1", "c", MemoryVectorJobState.Done);
        await f.AddJobAsync("t2", "a", MemoryVectorJobState.Dead, errorCode: "provider_error");

        var body = Ok(await f.For("t1").Requeue(new MemoryEmbeddingAdminController.RequeueRequest(), Ct));

        Assert.Equal(2, body.GetProperty("queued").GetInt32());
        Assert.False(body.GetProperty("runResumed").GetBoolean());
        Assert.Equal(MemoryVectorJobState.Pending, (await f.Jobs.GetAsync("t1", "t1|a|g0", Ct))!.State);
        Assert.Equal(MemoryVectorJobState.Done, (await f.Jobs.GetAsync("t1", "t1|c|g0", Ct))!.State);
        Assert.Equal(MemoryVectorJobState.Dead, (await f.Jobs.GetAsync("t2", "t2|a|g0", Ct))!.State);
        var entry = Assert.Single(await AuditAsync(f, "t1"), item => item.Action == SecurityAuditAction.MemoryVectorJobsRequeued);
        Assert.Contains("\"queued\":2", entry.Detail);
    }

    [Fact]
    public async Task TheJobList_ShowsTheOwnerAndTheMemoryOfAJob_OnlyToACallerWithReadAll()
    {
        var f = new Fixture();
        await f.AddJobAsync("t1", "a", MemoryVectorJobState.Dead, errorCode: "provider_error");

        var withReadAll = Ok(await f.For("t1", readAll: true).Jobs(null, null, 25, 0, Ct)).GetProperty("items")[0];
        var without = Ok(await f.For("t1", readAll: false).Jobs(null, null, 25, 0, Ct)).GetProperty("items")[0];

        Assert.Equal("user-1", withReadAll.GetProperty("userId").GetString());
        Assert.Equal("a", withReadAll.GetProperty("memoryId").GetString());
        Assert.Equal(JsonValueKind.Null, without.GetProperty("userId").ValueKind);
        Assert.Equal(JsonValueKind.Null, without.GetProperty("memoryId").ValueKind);
        // What the console needs to requeue and to read the failure stays.
        Assert.Equal("t1|a|g0", without.GetProperty("id").GetString());
        Assert.Equal("provider_error", without.GetProperty("errorCode").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requeue_OfAnEmptyOrBlankIdList_IsRefused_AndDoesNotRequeueEverything(bool blank)
    {
        var f = new Fixture();
        await f.AddJobAsync("t1", "a", MemoryVectorJobState.Dead, errorCode: "provider_error");
        IReadOnlyList<string> ids = blank ? ["", "  "] : [];

        var refused = Result(await f.For("t1").Requeue(new MemoryEmbeddingAdminController.RequeueRequest(ids), Ct));

        Assert.Equal(StatusCodes.Status400BadRequest, refused.Status);
        Assert.Equal("invalid_request", refused.Body.GetProperty("code").GetString());
        Assert.Equal(MemoryVectorJobState.Dead, (await f.Jobs.GetAsync("t1", "t1|a|g0", Ct))!.State);
    }

    [Fact]
    public async Task Requeue_OfListedIds_TouchesOnlyThose_AndTooManyIdsAre400()
    {
        var f = new Fixture();
        await f.AddJobAsync("t1", "a", MemoryVectorJobState.Dead, errorCode: "provider_error");
        await f.AddJobAsync("t1", "b", MemoryVectorJobState.Dead, errorCode: "provider_error");

        var body = Ok(await f.For("t1").Requeue(new MemoryEmbeddingAdminController.RequeueRequest(["t1|a|g0", "  "]), Ct));
        var tooMany = Result(await f.For("t1").Requeue(
            new MemoryEmbeddingAdminController.RequeueRequest(Enumerable.Range(0, 1001).Select(index => $"id-{index}").ToArray()), Ct));

        Assert.Equal(1, body.GetProperty("queued").GetInt32());
        Assert.Equal(MemoryVectorJobState.Dead, (await f.Jobs.GetAsync("t1", "t1|b|g0", Ct))!.State);
        Assert.Equal(StatusCodes.Status400BadRequest, tooMany.Status);
    }

    [Fact]
    public async Task Requeue_ResumesARunThatStoppedOnDeadJobs()
    {
        var f = new Fixture();
        var now = DateTimeOffset.UtcNow;
        await f.States.UpsertAsync(
            new MemoryEmbeddingState(
                "t1",
                new MemoryEmbeddingProfile(null, null, 4, 0),
                new MemoryReindexRun("run-1", MemoryReindexMode.Reindex, new MemoryEmbeddingProfile(null, null, 8, 1), MemoryReindexState.Failed, now, now, "a")
                {
                    ErrorCode = "jobs_dead"
                },
                now),
            Ct);
        await f.AddJobAsync("t1", "a", MemoryVectorJobState.Dead, generation: 1, errorCode: "provider_error");

        var body = Ok(await f.For("t1").Requeue(null, Ct));

        Assert.True(body.GetProperty("runResumed").GetBoolean());
        Assert.Equal(MemoryReindexState.Running, (await f.States.GetAsync("t1", Ct))!.Run!.State);
    }

    [Fact]
    public async Task WithoutTheVectorServices_TheRoutesAnswer404()
    {
        var controller = new MemoryEmbeddingAdminController()
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        Assert.IsType<NotFoundResult>(await controller.Status(Ct));
        Assert.IsType<NotFoundResult>(await controller.Cancel(Ct));
        Assert.IsType<NotFoundResult>(await controller.Jobs(null, null, 25, 0, Ct));
    }
}
