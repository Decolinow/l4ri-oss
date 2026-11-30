using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Memory.Vector;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Extensions.Web.MemoryGraph;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Vector;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// The embedding section of the tenant memory policy (<c>/api/admin/memory-policy</c>): the round trip with the effective and pending
/// values, the checks at save time, the tenant-only rule, the guard that refuses a change that needs a re-embedding (409), the audit
/// entry, and the validator itself.
/// </summary>
public sealed class AdminControllerMemoryEmbeddingPolicyTests
{
    private const string Tenant = "tenant-a";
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
        public MemoryEmbeddingProfileResolver Resolver { get; }
        public MemoryEmbeddingChangeGuard Guard { get; }
        public AdminController Controller { get; }
        public MemoryEmbeddingSelectionValidator Validator { get; }

        public Fixture(int hostDimensions = 4)
        {
            Resolver = new MemoryEmbeddingProfileResolver(States, Policies, hostDimensions);
            Guard = new MemoryEmbeddingChangeGuard(Policies, States, Resolver);
            var registry = new Mock<IModuleRegistry>();
            registry.Setup(r => r.ListRegistered()).Returns(
            [
                new ModuleDescriptor("openai", ModuleCategory.ModelProvider, "OpenAI"),
                new ModuleDescriptor("google", ModuleCategory.ModelProvider, "Google Gemini"),
                new ModuleDescriptor("anthropic", ModuleCategory.ModelProvider, "Anthropic"),
                new ModuleDescriptor("offline", ModuleCategory.ModelProvider, "Offline"),
                new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
            ]);
            var enablement = new Mock<IModuleEnablementStore>();
            enablement
                .Setup(store => store.GetAsync(Tenant, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string tenant, string module, CancellationToken _) => new ModuleEnablementRecord(
                    tenant, module, module is "openai" or "anthropic" or "qdrant", DateTimeOffset.UtcNow, "test"));
            var services = new ServiceCollection()
                .AddSingleton<IEmbeddingGeneratorFactory>(new FakeEmbeddingFactory("openai"))
                .AddSingleton<IEmbeddingGeneratorFactory>(new FakeEmbeddingFactory("google"))
                .BuildServiceProvider();
            Validator = new MemoryEmbeddingSelectionValidator(registry.Object, enablement.Object, services.GetServices<IEmbeddingGeneratorFactory>());
            Controller = new AdminController(
                Mock.Of<ISystemSettingsStore>(),
                Mock.Of<IUserAccessStore>(),
                Mock.Of<IAgentRegistry>(),
                Mock.Of<IToolRegistry>(),
                Mock.Of<IBudgetStore>(),
                Mock.Of<IRagCatalogStore>(),
                Mock.Of<IIntegrationCatalogStore>(),
                Mock.Of<IChatClientProvider>(),
                registry.Object,
                new ConfigurationBuilder().Build(),
                Policies,
                Mock.Of<IMemoryAuditStore>(),
                Audit,
                Mock.Of<IUsageAnalyticsService>(),
                Mock.Of<IBudgetProgressService>(),
                enablement.Object,
                Mock.Of<IRagPolicyStore>(),
                Mock.Of<IMemoryPolicyTemplateStore>(),
                Mock.Of<IMemoryRankingPolicyStore>(),
                Mock.Of<ISkillCatalog>(),
                embeddingGuard: Guard)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(
                            [new Claim(LariClaimTypes.TenantId, Tenant), new Claim(ClaimTypes.NameIdentifier, "admin-1")], "test")),
                        RequestServices = services
                    }
                }
            };
        }

        public Task RecordProfileAsync(int dimensions = 4, string? module = null, string? model = null)
            => States.UpsertAsync(new MemoryEmbeddingState(Tenant, new MemoryEmbeddingProfile(module, model, dimensions, 0), null, DateTimeOffset.UtcNow)).AsTask();
    }

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web);

    private static (int Status, JsonElement Body) Rejected(IActionResult result)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        return (objectResult.StatusCode ?? 0, JsonSerializer.SerializeToElement(objectResult.Value, Web));
    }

    private static UpdateMemoryPolicyRequest Save(MemoryEmbeddingPolicyRequest? embedding, bool isEnabled = true, int? retention = null)
        => new(isEnabled, retention, null, embedding);

    private static async Task<IReadOnlyList<SecurityAuditEntry>> AuditAsync(Fixture f) => await f.Audit.ListAsync(Tenant, null, 100, Ct);

    // ---- the round trip ------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheTenantPolicy_StartsOnTheHostDefault_AndSaysSo()
    {
        var f = new Fixture(hostDimensions: 4);

        var body = Body(await f.Controller.GetMemoryPolicy(null, Ct));

        var embedding = body.GetProperty("embedding");
        Assert.Equal(JsonValueKind.Null, embedding.GetProperty("module").ValueKind);
        Assert.Equal(JsonValueKind.Null, embedding.GetProperty("dimensions").ValueKind);
        var effective = embedding.GetProperty("effective");
        Assert.Equal("host", effective.GetProperty("source").GetString());
        Assert.Equal(4, effective.GetProperty("dimensions").GetInt32());
        Assert.Equal(JsonValueKind.Null, embedding.GetProperty("pending").ValueKind);
        Assert.False(embedding.GetProperty("hasVectorData").GetBoolean());
    }

    [Fact]
    public async Task SavingTheEmbedding_RoundTrips_WithTheCanonicalModuleName_AndTheEffectiveValues()
    {
        var f = new Fixture();

        var saved = Body(await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest("OpenAI", "text-embedding-3-small", 1536), retention: 30), Ct));
        var read = Body(await f.Controller.GetMemoryPolicy(null, Ct));

        foreach (var body in new[] { saved, read })
        {
            var embedding = body.GetProperty("embedding");
            Assert.Equal("openai", embedding.GetProperty("module").GetString());
            Assert.Equal("text-embedding-3-small", embedding.GetProperty("model").GetString());
            Assert.Equal(1536, embedding.GetProperty("dimensions").GetInt32());
            Assert.Equal("policy", embedding.GetProperty("effective").GetProperty("source").GetString());
            Assert.Equal(1536, embedding.GetProperty("effective").GetProperty("dimensions").GetInt32());
            Assert.Equal(30, body.GetProperty("retentionDays").GetInt32());
        }

        Assert.Equal(new MemoryEmbeddingPolicy("openai", "text-embedding-3-small", 1536), (await f.Policies.GetAsync(Tenant, Ct)).Embedding);
    }

    [Fact]
    public async Task ASaveThatDoesNotSendTheSection_KeepsWhatIsStored_AndAnEmptySectionResetsIt()
    {
        var f = new Fixture();
        await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest(Dimensions: 768)), Ct);

        var kept = Body(await f.Controller.UpdateMemoryPolicy(null, Save(null, retention: 5), Ct));
        Assert.Equal(768, kept.GetProperty("embedding").GetProperty("dimensions").GetInt32());

        var reset = Body(await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest()), Ct));
        Assert.Equal(JsonValueKind.Null, reset.GetProperty("embedding").GetProperty("dimensions").ValueKind);
        Assert.Null((await f.Policies.GetAsync(Tenant, Ct)).Embedding);
    }

    [Fact]
    public async Task SavingTheGraphSection_DoesNotWipeTheEmbedding()
    {
        var f = new Fixture();
        await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest(Dimensions: 768)), Ct);

        await f.Controller.UpdateMemoryPolicy(null, new UpdateMemoryPolicyRequest(true, null, new MemoryGraphExtractionPolicyRequest(Enabled: "off")), Ct);

        Assert.Equal(768, (await f.Policies.GetAsync(Tenant, Ct)).Embedding!.Dimensions);
    }

    [Fact]
    public async Task TheAgentScope_NeverCarriesTheSection_AndRejectsIt()
    {
        var f = new Fixture();
        var agent = Guid.NewGuid();
        await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest(Dimensions: 768)), Ct);

        var rejected = Rejected(await f.Controller.UpdateMemoryPolicy(agent, Save(new MemoryEmbeddingPolicyRequest(Dimensions: 16)), Ct));
        Assert.Equal(StatusCodes.Status400BadRequest, rejected.Status);
        Assert.Equal("embedding_tenant_only", rejected.Body.GetProperty("code").GetString());

        var scoped = Body(await f.Controller.UpdateMemoryPolicy(agent, Save(null, retention: 2), Ct));
        Assert.Equal(JsonValueKind.Null, scoped.GetProperty("embedding").ValueKind);
        Assert.Equal(768, (await f.Policies.GetAsync(Tenant, Ct)).Embedding!.Dimensions);
        Assert.Equal(JsonValueKind.Null, Body(await f.Controller.GetMemoryPolicy(agent, Ct)).GetProperty("embedding").ValueKind);
    }

    // ---- the checks at save time -------------------------------------------------------------------------------------

    [Theory]
    [InlineData("nope", null, null, "unknown_embedding_module")]
    [InlineData("qdrant", null, null, "unknown_embedding_module")]
    [InlineData("offline", null, null, "unknown_embedding_module")]
    [InlineData("google", null, null, "embedding_module_not_enabled")]
    [InlineData("openai", null, 0, "invalid_dimensions")]
    [InlineData(null, null, 8193, "invalid_dimensions")]
    [InlineData(null, null, -1, "invalid_dimensions")]
    public async Task ABadSelection_IsRefusedWithACode_AndNothingIsStoredOrAudited(string? module, string? model, int? dimensions, string code)
    {
        var f = new Fixture();

        var rejected = Rejected(await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest(module, model, dimensions)), Ct));

        Assert.Equal(StatusCodes.Status400BadRequest, rejected.Status);
        Assert.Equal(code, rejected.Body.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(rejected.Body.GetProperty("message").GetString()));
        Assert.Null((await f.Policies.GetAsync(Tenant, Ct)).Embedding);
        Assert.Empty(await AuditAsync(f));
    }

    [Fact]
    public async Task ANameThatIsTooLong_IsRefused()
    {
        var f = new Fixture();

        var rejected = Rejected(await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest(Model: new string('m', 201))), Ct));

        Assert.Equal("invalid_embedding", rejected.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheBoundsOfTheDimensions_AreAccepted()
    {
        var f = new Fixture();

        Assert.IsType<OkObjectResult>(await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest(Dimensions: 1)), Ct));
        Assert.IsType<OkObjectResult>(await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest(Dimensions: 8192)), Ct));
    }

    // ---- the guard ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ATenantWithoutVectors_MayChangeTheEmbeddingFreely()
    {
        var f = new Fixture();
        await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest(Dimensions: 768)), Ct);

        var changed = await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest("openai", "m", 1536)), Ct);

        Assert.IsType<OkObjectResult>(changed);
        Assert.Equal(1536, (await f.Policies.GetAsync(Tenant, Ct)).Embedding!.Dimensions);
    }

    [Fact]
    public async Task AChangeThatNeedsAReindex_IsRefusedWith409_NamingBothProfiles_AndNothingIsSaved()
    {
        var f = new Fixture();
        await f.RecordProfileAsync(dimensions: 4);

        var rejected = Rejected(await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest("openai", "text-embedding-3-small", 1536), retention: 9), Ct));

        Assert.Equal(StatusCodes.Status409Conflict, rejected.Status);
        Assert.Equal("memory_embedding_change_requires_reindex", rejected.Body.GetProperty("code").GetString());
        var message = rejected.Body.GetProperty("message").GetString()!;
        Assert.Contains("host default / module default model / 4 dimensions", message);
        Assert.Contains("openai / text-embedding-3-small / 1536 dimensions", message);
        Assert.Contains("POST /api/admin/memory/embedding/reindex", message);
        Assert.Equal(4, rejected.Body.GetProperty("current").GetProperty("dimensions").GetInt32());
        Assert.Equal(1536, rejected.Body.GetProperty("requested").GetProperty("dimensions").GetInt32());
        // Nothing was saved: not the embedding and not the retention that came with it.
        var after = await f.Policies.GetAsync(Tenant, Ct);
        Assert.Null(after.Embedding);
        Assert.Null(after.RetentionPeriod);
        Assert.Empty(await AuditAsync(f));
    }

    [Fact]
    public async Task ASaveThatLeavesTheEmbeddingAlone_PassesWhileVectorsExist_EvenIfTheHostDefaultMoved()
    {
        var f = new Fixture(hostDimensions: 8);
        await f.RecordProfileAsync(dimensions: 4);

        var withoutSection = await f.Controller.UpdateMemoryPolicy(null, Save(null, retention: 3), Ct);
        var emptySection = await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest()), Ct);

        Assert.IsType<OkObjectResult>(withoutSection);
        Assert.IsType<OkObjectResult>(emptySection);
    }

    [Fact]
    public async Task APolicyThatResolvesToTheRecordedProfile_IsNotAChange()
    {
        var f = new Fixture(hostDimensions: 4);
        await f.RecordProfileAsync(dimensions: 4, model: "m1");

        var saved = await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest(Model: "m1", Dimensions: 4)), Ct);

        Assert.IsType<OkObjectResult>(saved);
    }

    [Fact]
    public async Task TheStatus_ShowsThePendingChange_AndTheHostDefaultThatMoved()
    {
        var f = new Fixture(hostDimensions: 8);
        await f.RecordProfileAsync(dimensions: 4);

        var embedding = Body(await f.Controller.GetMemoryPolicy(null, Ct)).GetProperty("embedding");

        Assert.Equal("active", embedding.GetProperty("effective").GetProperty("source").GetString());
        Assert.Equal(4, embedding.GetProperty("effective").GetProperty("dimensions").GetInt32());
        Assert.Equal(8, embedding.GetProperty("pending").GetProperty("dimensions").GetInt32());
        Assert.True(embedding.GetProperty("hostDefaultChanged").GetBoolean());
        Assert.True(embedding.GetProperty("hasVectorData").GetBoolean());
        Assert.Equal(8, embedding.GetProperty("hostDefault").GetProperty("dimensions").GetInt32());
    }

    // ---- the audit entry ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AChangeOfTheEmbedding_IsAudited_WithTheOldAndNewValuesOnly_AndAnUnchangedOneIsNot()
    {
        var f = new Fixture();
        await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest("openai", "m1", 768)), Ct);
        await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest("openai", "m1", 768), retention: 4), Ct);
        await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryEmbeddingPolicyRequest("openai", "m2", 768)), Ct);

        var entries = (await AuditAsync(f)).Where(entry => entry.Action == SecurityAuditAction.MemoryEmbeddingPolicyChanged).ToList();

        Assert.Equal(2, entries.Count);
        var latest = entries.OrderByDescending(entry => entry.Timestamp).First();
        Assert.Equal("memory-embedding", latest.Identifier);
        Assert.Equal("admin-1", latest.UserId);
        using var detail = JsonDocument.Parse(latest.Detail);
        Assert.Equal("m1", detail.RootElement.GetProperty("from").GetProperty("model").GetString());
        Assert.Equal("m2", detail.RootElement.GetProperty("to").GetProperty("model").GetString());
    }

    // ---- the validator ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheValidator_AcceptsAnEmptyRequest_AsTheHostDefault_AndNormalisesTheNames()
    {
        var f = new Fixture();

        var empty = await f.Validator.ValidateAsync(Tenant, new MemoryEmbeddingPolicyRequest(), Ct);
        var named = await f.Validator.ValidateAsync(Tenant, new MemoryEmbeddingPolicyRequest("  Google Gemini ", "  ", 3), Ct);

        Assert.True(empty.IsValid);
        Assert.True(empty.Policy!.IsDefault);
        // A display name resolves to the module, which is not enabled for this tenant.
        Assert.Equal("embedding_module_not_enabled", named.Code);
        var openai = await f.Validator.ValidateAsync(Tenant, new MemoryEmbeddingPolicyRequest(" OpenAI ", "  m  ", 3), Ct);
        Assert.Equal(new MemoryEmbeddingPolicy("openai", "m", 3), openai.Policy);
    }
}
