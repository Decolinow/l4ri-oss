using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Extensions.Web.MemoryGraph;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>
/// The memory graph extraction section of the tenant memory policy (<c>/api/admin/memory-policy</c>): the round trip, the checks of the
/// provider and the model at save time (a clear 400 with a code), the tenant-only rule, the audit entry and the validator itself.
/// </summary>
public sealed class AdminControllerMemoryGraphPolicyTests
{
    private const string Tenant = "tenant-a";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private abstract class StubClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    private sealed class ListingClient(params string[] models) : StubClient, ILariModelProvider
    {
        public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LariModelInfo>>(models.Select(id => new LariModelInfo(id, id, null)).ToList());
    }

    /// <summary>A provider whose model catalog cannot be read at all.</summary>
    private sealed class OpaqueClient : StubClient
    {
    }

    private sealed class Fixture
    {
        public InMemoryMemoryPolicyStore Policies { get; } = new();
        public InMemorySecurityAuditStore Audit { get; } = new();
        public AdminController Controller { get; }
        public MemoryGraphSelectionValidator Validator { get; }

        public Fixture()
        {
            var registry = new Mock<IModuleRegistry>();
            registry.Setup(r => r.ListRegistered()).Returns(
            [
                new ModuleDescriptor("anthropic", ModuleCategory.ModelProvider, "Anthropic"),
                new ModuleDescriptor("google", ModuleCategory.ModelProvider, "Google Gemini"),
                new ModuleDescriptor("openai", ModuleCategory.ModelProvider, "OpenAI"),
                new ModuleDescriptor("unconfigured", ModuleCategory.ModelProvider, "Unconfigured"),
                new ModuleDescriptor("opaque", ModuleCategory.ModelProvider, "Opaque"),
                new ModuleDescriptor("qdrant", ModuleCategory.VectorStorage, "Qdrant")
            ]);
            var enablement = new Mock<IModuleEnablementStore>();
            enablement
                .Setup(store => store.GetAsync(Tenant, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string tenant, string module, CancellationToken _) => new ModuleEnablementRecord(
                    tenant, module, module is "anthropic" or "google" or "unconfigured" or "opaque" or "qdrant", DateTimeOffset.UtcNow, "test"));
            var chatClients = new Mock<IChatClientProvider>();
            chatClients.Setup(provider => provider.GetClientAsync("anthropic", Tenant, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IChatClient?>(new ListingClient("claude-small", "claude-large")));
            chatClients.Setup(provider => provider.GetClientAsync("google", Tenant, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IChatClient?>(new ListingClient("gemini-check")));
            chatClients.Setup(provider => provider.GetClientAsync("opaque", Tenant, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IChatClient?>(new OpaqueClient()));
            chatClients.Setup(provider => provider.GetClientAsync("unconfigured", Tenant, It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IChatClient?>((IChatClient?)null));

            var services = new ServiceCollection().BuildServiceProvider();
            Validator = new MemoryGraphSelectionValidator(chatClients.Object, registry.Object, enablement.Object, services);
            Controller = new AdminController(
                Mock.Of<ISystemSettingsStore>(),
                Mock.Of<IUserAccessStore>(),
                Mock.Of<IAgentRegistry>(),
                Mock.Of<IToolRegistry>(),
                Mock.Of<IBudgetStore>(),
                Mock.Of<IRagCatalogStore>(),
                Mock.Of<IIntegrationCatalogStore>(),
                chatClients.Object,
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
                Mock.Of<ISkillCatalog>())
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
    }

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web);

    private static (int Status, JsonElement Body) Rejected(IActionResult result)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        return (objectResult.StatusCode ?? 0, JsonSerializer.SerializeToElement(objectResult.Value, Web));
    }

    private static UpdateMemoryPolicyRequest Save(MemoryGraphExtractionPolicyRequest? graph, bool isEnabled = true, int? retention = null)
        => new(isEnabled, retention, graph);

    [Theory]
    [InlineData(36501)]
    [InlineData(1_000_000)]
    [InlineData(int.MaxValue)]
    public async Task ARetentionAboveTheMaximum_IsRefused_AndNothingIsSaved(int days)
    {
        var f = new Fixture();

        var result = await f.Controller.UpdateMemoryPolicy(null, Save(null, retention: days), Ct);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null((await f.Policies.GetAsync(Tenant, Ct)).RetentionPeriod);
    }

    // ---- the round trip ------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheMemoryScope_IsSharedUntilAnAgentIsGivenItsOwn_AndASaveWithoutItKeepsWhatIsStored()
    {
        var f = new Fixture();
        var agent = Guid.NewGuid();

        var initial = Body(await f.Controller.GetMemoryPolicy(agent, Ct));
        var saved = Body(await f.Controller.UpdateMemoryPolicy(agent, Save(null) with { Scope = "agent" }, Ct));
        var kept = Body(await f.Controller.UpdateMemoryPolicy(agent, Save(null, retention: 5), Ct));
        var tenant = Body(await f.Controller.GetMemoryPolicy(null, Ct));

        Assert.Equal("Shared", initial.GetProperty("scope").GetString());
        Assert.Equal("Agent", saved.GetProperty("scope").GetString());
        Assert.Equal("Agent", kept.GetProperty("scope").GetString());
        Assert.Equal("Shared", tenant.GetProperty("scope").GetString());
    }

    [Theory]
    [InlineData("everyone")]
    [InlineData("1")]
    public async Task AnUnknownMemoryScope_IsRefused_AndNothingIsSaved(string scope)
    {
        var f = new Fixture();

        var rejected = Rejected(await f.Controller.UpdateMemoryPolicy(null, Save(null) with { Scope = scope }, Ct));

        Assert.Equal("memory_scope_invalid", rejected.Body.GetProperty("code").GetString());
        Assert.Equal(MemoryScope.Shared, (await f.Policies.GetAsync(Tenant, Ct)).Scope);
    }

    [Fact]
    public async Task TheTenantPolicy_StartsWithNoChoice_AndReportsTheInheritedShape()
    {
        var f = new Fixture();

        var body = Body(await f.Controller.GetMemoryPolicy(null, Ct));

        // A default nobody saved has no date and no author.
        Assert.Equal(JsonValueKind.Null, body.GetProperty("updatedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("updatedBy").ValueKind);

        var graph = body.GetProperty("graphExtraction");
        Assert.Equal("inherit", graph.GetProperty("enabled").GetString());
        Assert.Equal(JsonValueKind.Null, graph.GetProperty("provider").ValueKind);
        Assert.Equal(JsonValueKind.Null, graph.GetProperty("model").ValueKind);
        Assert.Equal(JsonValueKind.Null, graph.GetProperty("verificationMode").ValueKind);
    }

    [Fact]
    public async Task SavingTheChoices_RoundTripsThroughThePolicyRoutes_WithTheCanonicalProviderName()
    {
        var f = new Fixture();
        var request = new MemoryGraphExtractionPolicyRequest(
            Enabled: "on", Provider: "Anthropic", Model: "CLAUDE-SMALL", VerificationProvider: "google", VerificationModel: "gemini-check",
            VerificationMode: "all", MinConfidence: 0.7);

        var saved = Body(await f.Controller.UpdateMemoryPolicy(null, Save(request, retention: 30), Ct));
        var read = Body(await f.Controller.GetMemoryPolicy(null, Ct));

        foreach (var body in new[] { saved, read })
        {
            var graph = body.GetProperty("graphExtraction");
            Assert.Equal("on", graph.GetProperty("enabled").GetString());
            Assert.Equal("anthropic", graph.GetProperty("provider").GetString());
            Assert.Equal("claude-small", graph.GetProperty("model").GetString());
            Assert.Equal("google", graph.GetProperty("verificationProvider").GetString());
            Assert.Equal("gemini-check", graph.GetProperty("verificationModel").GetString());
            Assert.Equal("All", graph.GetProperty("verificationMode").GetString());
            Assert.Equal(0.7, graph.GetProperty("minConfidence").GetDouble());
            Assert.Equal(30, body.GetProperty("retentionDays").GetInt32());
        }

        var stored = (await f.Policies.GetAsync(Tenant, Ct)).GraphExtraction!;
        Assert.Equal(MemoryGraphExtractionSwitch.On, stored.Enabled);
        Assert.Equal(MemoryGraphVerificationMode.All, stored.VerificationMode);
    }

    [Fact]
    public async Task ASaveThatDoesNotSendTheSection_KeepsWhatIsStored_AndAnEmptySectionResetsIt()
    {
        var f = new Fixture();
        await f.Controller.UpdateMemoryPolicy(
            null, Save(new MemoryGraphExtractionPolicyRequest(Enabled: "off", Provider: "anthropic", Model: "claude-large")), Ct);

        // An older client saves the retention only.
        var kept = Body(await f.Controller.UpdateMemoryPolicy(null, Save(null, retention: 5), Ct));
        Assert.Equal("off", kept.GetProperty("graphExtraction").GetProperty("enabled").GetString());
        Assert.Equal("claude-large", kept.GetProperty("graphExtraction").GetProperty("model").GetString());

        // An empty section means "inherit everything".
        var reset = Body(await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryGraphExtractionPolicyRequest()), Ct));
        Assert.Equal("inherit", reset.GetProperty("graphExtraction").GetProperty("enabled").GetString());
        Assert.Equal(JsonValueKind.Null, reset.GetProperty("graphExtraction").GetProperty("provider").ValueKind);
        Assert.Null((await f.Policies.GetAsync(Tenant, Ct)).GraphExtraction);
    }

    [Fact]
    public async Task TheAgentScope_NeverCarriesTheSection_AndRejectsIt()
    {
        var f = new Fixture();
        var agent = Guid.NewGuid();
        await f.Controller.UpdateMemoryPolicy(null, Save(new MemoryGraphExtractionPolicyRequest(Provider: "anthropic")), Ct);

        var rejected = Rejected(await f.Controller.UpdateMemoryPolicy(agent, Save(new MemoryGraphExtractionPolicyRequest(Provider: "anthropic")), Ct));
        Assert.Equal(StatusCodes.Status400BadRequest, rejected.Status);
        Assert.Equal("graph_extraction_tenant_only", rejected.Body.GetProperty("code").GetString());

        // The agent override of retention does not touch the tenant section and does not show it.
        var scoped = Body(await f.Controller.UpdateMemoryPolicy(agent, Save(null, retention: 2), Ct));
        Assert.Equal(JsonValueKind.Null, scoped.GetProperty("graphExtraction").ValueKind);
        Assert.Equal("anthropic", (await f.Policies.GetAsync(Tenant, Ct)).GraphExtraction!.Provider);
        Assert.Null((await f.Policies.GetAsync(Tenant, new Lari.AI.Core.Agents.Domain.AgentId(agent), Ct)).GraphExtraction);
        Assert.Equal(JsonValueKind.Null, Body(await f.Controller.GetMemoryPolicy(agent, Ct)).GetProperty("graphExtraction").ValueKind);
    }

    // ---- the checks at save time ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("nope", null, null, "unknown_provider")]
    [InlineData("qdrant", null, null, "unknown_provider")]
    [InlineData("openai", null, null, "provider_not_enabled")]
    [InlineData("unconfigured", null, null, "provider_not_configured")]
    [InlineData("anthropic", "no-such-model", null, "unknown_model")]
    [InlineData(null, "claude-small", null, "model_needs_provider")]
    [InlineData("anthropic", "claude-small", "bogus", "invalid_enabled")]
    [InlineData("anthropic", null, "1", "invalid_enabled")]
    public async Task AnInvalidSelection_IsRejectedAtSaveTime_WithAClearCode_AndNothingIsStored(
        string? provider, string? model, string? enabled, string expectedCode)
    {
        var f = new Fixture();

        var rejected = Rejected(await f.Controller.UpdateMemoryPolicy(
            null, Save(new MemoryGraphExtractionPolicyRequest(Enabled: enabled, Provider: provider, Model: model)), Ct));

        Assert.Equal(StatusCodes.Status400BadRequest, rejected.Status);
        Assert.Equal(expectedCode, rejected.Body.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(rejected.Body.GetProperty("message").GetString()));
        Assert.Null((await f.Policies.GetAsync(Tenant, Ct)).GraphExtraction);
        Assert.Empty(await f.Audit.ListAsync(Tenant, null, 10, Ct));
    }

    [Theory]
    [InlineData("anthropic", null, "google", "no-such-model", null, null, "unknown_model")]
    [InlineData("anthropic", null, null, "gemini-check", null, null, "model_needs_provider")]
    [InlineData("anthropic", null, "openai", null, null, null, "provider_not_enabled")]
    [InlineData("anthropic", null, null, null, "sometimes", null, "invalid_verification_mode")]
    [InlineData("anthropic", null, null, null, "2", null, "invalid_verification_mode")]
    [InlineData("anthropic", null, null, null, null, 1.5, "invalid_min_confidence")]
    [InlineData("anthropic", null, null, null, null, -0.1, "invalid_min_confidence")]
    public async Task AnInvalidVerificationOrThreshold_IsRejectedToo(
        string provider, string? model, string? verificationProvider, string? verificationModel, string? mode, double? minConfidence, string expectedCode)
    {
        var f = new Fixture();

        var rejected = Rejected(await f.Controller.UpdateMemoryPolicy(
            null,
            Save(new MemoryGraphExtractionPolicyRequest(
                Provider: provider, Model: model, VerificationProvider: verificationProvider, VerificationModel: verificationModel,
                VerificationMode: mode, MinConfidence: minConfidence)),
            Ct));

        Assert.Equal(StatusCodes.Status400BadRequest, rejected.Status);
        Assert.Equal(expectedCode, rejected.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task ANameThatIsTooLong_IsRejected()
    {
        var f = new Fixture();

        var rejected = Rejected(await f.Controller.UpdateMemoryPolicy(
            null, Save(new MemoryGraphExtractionPolicyRequest(Provider: "anthropic", Model: new string('m', 201))), Ct));

        Assert.Equal("invalid_selection", rejected.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AProviderWhoseCatalogCannotBeRead_AcceptsAnyModelName()
    {
        var f = new Fixture();

        var result = await f.Validator.ValidateAsync(
            Tenant, new MemoryGraphExtractionPolicyRequest(Provider: "opaque", Model: "whatever-it-is"), Ct);

        Assert.True(result.IsValid);
        Assert.Equal("whatever-it-is", result.Policy!.Model);
    }

    // ---- the audit -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task AChange_IsAudited_AndASaveThatChangesNothingIsNot()
    {
        var f = new Fixture();
        var request = new MemoryGraphExtractionPolicyRequest(Enabled: "on", Provider: "anthropic", Model: "claude-small");

        await f.Controller.UpdateMemoryPolicy(null, Save(request), Ct);
        await f.Controller.UpdateMemoryPolicy(null, Save(request, retention: 9), Ct);
        await f.Controller.UpdateMemoryPolicy(null, Save(request with { Model = "claude-large" }), Ct);

        var entries = await f.Audit.ListAsync(Tenant, null, 10, Ct);
        Assert.Equal(2, entries.Count);
        Assert.All(entries, entry =>
        {
            Assert.Equal(SecurityAuditAction.MemoryGraphPolicyChanged, entry.Action);
            Assert.Equal("memory-graph-extraction", entry.Identifier);
            Assert.Equal("admin-1", entry.UserId);
        });
        var newest = JsonDocument.Parse(entries.OrderByDescending(entry => entry.Timestamp).First().Detail!).RootElement;
        Assert.Equal("claude-small", newest.GetProperty("from").GetProperty("model").GetString());
        Assert.Equal("claude-large", newest.GetProperty("to").GetProperty("model").GetString());
    }
}
