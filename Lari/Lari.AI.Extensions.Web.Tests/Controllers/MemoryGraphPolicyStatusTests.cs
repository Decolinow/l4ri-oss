using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Memory.Domain;
using Lari.AI.Core.Memory.Graph;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Memory.Graph;
using Lari.AI.Runtime.Memory.Graph.Extraction;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>The graph status and the extraction preview with the tenant memory policy: the effective provider, model and source.</summary>
public sealed class MemoryGraphPolicyStatusTests
{
    private const string Tenant = "t";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class MetadataClient(string provider, string model) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata(provider, null, model) : null;

        public void Dispose()
        {
        }
    }

    private sealed class Clients(params (string Name, IChatClient Client)[] named) : IMemoryGraphChatClientResolver
    {
        private readonly IChatClient _default = new MetadataClient("tenant-default-provider", "tenant-default-model");

        public ValueTask<IChatClient?> ResolveAsync(string? clientName, string tenantId, CancellationToken cancellationToken)
            => ValueTask.FromResult<IChatClient?>(named.FirstOrDefault(entry => entry.Name == clientName).Client ?? _default);

        public ValueTask<IChatClient?> ResolveExactAsync(string clientName, string tenantId, CancellationToken cancellationToken)
            => ValueTask.FromResult<IChatClient?>(named.FirstOrDefault(entry => entry.Name == clientName).Client);
    }

    private sealed class FixedExtractor : IMemoryGraphExtractor
    {
        public string Version => "fixed/1";

        public int Calls { get; private set; }

        public Task<MemoryGraphExtraction> ExtractAsync(MemoryGraphExtractionRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new MemoryGraphExtraction([], [], new ExtractionStats()));
        }
    }

    private static async Task<(MemoryGraphAdminController Controller, FixedExtractor Extractor)> CreateAsync(
        MemoryGraphExtractionPolicy? policy, MemoryGraphOptions? host = null, bool hostEnabled = true)
    {
        var options = host ?? new MemoryGraphOptions();
        options.Enabled = hostEnabled;
        var store = new InMemoryMemoryPolicyStore();
        await store.UpsertAsync(
            new MemoryGovernancePolicy(Tenant, null, true, null, DateTimeOffset.UtcNow, "admin", policy), Ct);
        var settings = new MemoryGraphSettingsResolver(
            new Clients(("anthropic", new MetadataClient("anthropic", "claude-default"))), options, store);
        var extractor = new FixedExtractor();
        var controller = new MemoryGraphAdminController(
            new InMemoryMemoryAuditStore(),
            new InMemoryMemoryGraphStore(),
            new InMemoryMemoryGraphJobStore(),
            hostEnabled ? extractor : null,
            recall: null,
            memory: null,
            audit: new InMemorySecurityAuditStore(),
            settings: settings)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [
                            new Claim(ClaimTypes.NameIdentifier, "u1"),
                            new Claim(LariClaimTypes.TenantId, Tenant),
                            new Claim(LariClaimTypes.Permission, LariPermissions.KnowledgeManage)
                        ], "test"))
                }
            }
        };
        return (controller, extractor);
    }

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web);

    [Fact]
    public async Task Status_WithNoPolicy_ReportsTheTenantDefaultProviderAndItsModel()
    {
        var (controller, _) = await CreateAsync(null);

        var body = Body(await controller.Status(Ct));

        Assert.True(body.GetProperty("extractionEnabled").GetBoolean());
        Assert.True(body.GetProperty("hostEnabled").GetBoolean());
        Assert.Equal("inherit", body.GetProperty("policySwitch").GetString());
        var extraction = body.GetProperty("extraction");
        Assert.Equal("tenant-default-provider", extraction.GetProperty("provider").GetString());
        Assert.Equal("tenant-default-model", extraction.GetProperty("model").GetString());
        Assert.Equal("tenant-default", extraction.GetProperty("source").GetString());
        Assert.True(body.GetProperty("verification").GetProperty("inheritsExtraction").GetBoolean());
        Assert.Equal("Relations", body.GetProperty("verification").GetProperty("mode").GetString());
        Assert.Equal("host", body.GetProperty("verification").GetProperty("modeSource").GetString());
        Assert.Equal(0.6, body.GetProperty("minConfidence").GetDouble());
    }

    [Fact]
    public async Task Status_ReportsTheHostChoice_AsHost()
    {
        var host = new MemoryGraphOptions { Extraction = new() { ChatClient = "anthropic", Model = "claude-host" } };
        var (controller, _) = await CreateAsync(null, host);

        var extraction = Body(await controller.Status(Ct)).GetProperty("extraction");

        Assert.Equal("anthropic", extraction.GetProperty("provider").GetString());
        Assert.Equal("claude-host", extraction.GetProperty("model").GetString());
        Assert.Equal("host", extraction.GetProperty("source").GetString());
    }

    [Fact]
    public async Task Status_ReportsThePolicyChoice_AsPolicy_AndTheVerificationSeparately()
    {
        var host = new MemoryGraphOptions { Extraction = new() { ChatClient = "anthropic", Model = "claude-host" } };
        var policy = new MemoryGraphExtractionPolicy(
            Provider: "anthropic", Model: "claude-policy", VerificationProvider: "anthropic", VerificationModel: "claude-check",
            VerificationMode: MemoryGraphVerificationMode.All, MinConfidence: 0.9);
        var (controller, _) = await CreateAsync(policy, host);

        var body = Body(await controller.Status(Ct));

        Assert.Equal("policy", body.GetProperty("extraction").GetProperty("source").GetString());
        Assert.Equal("claude-policy", body.GetProperty("extraction").GetProperty("model").GetString());
        var verification = body.GetProperty("verification");
        Assert.False(verification.GetProperty("inheritsExtraction").GetBoolean());
        Assert.Equal("claude-check", verification.GetProperty("target").GetProperty("model").GetString());
        Assert.Equal("policy", verification.GetProperty("target").GetProperty("source").GetString());
        Assert.Equal("All", verification.GetProperty("mode").GetString());
        Assert.Equal("policy", verification.GetProperty("modeSource").GetString());
        Assert.Equal(0.9, body.GetProperty("minConfidence").GetDouble());
        Assert.Equal("policy", body.GetProperty("minConfidenceSource").GetString());
    }

    [Fact]
    public async Task Status_WithAPolicyProviderThatIsNotUsable_ReportsTheHostDefaultThatServes()
    {
        var host = new MemoryGraphOptions { Extraction = new() { Model = "host-model" } };
        var (controller, _) = await CreateAsync(new MemoryGraphExtractionPolicy(Provider: "gone", Model: "m"), host);

        var extraction = Body(await controller.Status(Ct)).GetProperty("extraction");

        Assert.Equal("host", extraction.GetProperty("source").GetString());
        Assert.Equal("host-model", extraction.GetProperty("model").GetString());
    }

    [Fact]
    public async Task Status_WhenThePolicySwitchesTheExtractionOff_SaysWhy()
    {
        var (controller, _) = await CreateAsync(new MemoryGraphExtractionPolicy(Enabled: MemoryGraphExtractionSwitch.Off));

        var body = Body(await controller.Status(Ct));

        Assert.False(body.GetProperty("extractionEnabled").GetBoolean());
        Assert.True(body.GetProperty("hostEnabled").GetBoolean());
        Assert.Equal("off", body.GetProperty("policySwitch").GetString());
    }

    [Fact]
    public async Task Status_WhenTheHostHasTheGraphOff_ThePolicyOnCannotEnableIt()
    {
        var (controller, _) = await CreateAsync(new MemoryGraphExtractionPolicy(Enabled: MemoryGraphExtractionSwitch.On), hostEnabled: false);

        var body = Body(await controller.Status(Ct));

        Assert.False(body.GetProperty("extractionEnabled").GetBoolean());
        Assert.False(body.GetProperty("hostEnabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("policySwitch").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("extraction").ValueKind);
    }

    [Fact]
    public async Task Preview_UsesThePolicy_ReportsWhatServedIt_AndIsConflictWhenThePolicyIsOff()
    {
        var (controller, extractor) = await CreateAsync(new MemoryGraphExtractionPolicy(Provider: "anthropic", Model: "claude-policy"));

        var body = Body(await controller.Preview(new MemoryGraphAdminController.PreviewRequest("I live in Lisbon", null), Ct));

        Assert.Equal(1, extractor.Calls);
        Assert.Equal("claude-policy", body.GetProperty("extraction").GetProperty("model").GetString());
        Assert.Equal("policy", body.GetProperty("extraction").GetProperty("source").GetString());

        var (off, offExtractor) = await CreateAsync(new MemoryGraphExtractionPolicy(Enabled: MemoryGraphExtractionSwitch.Off));
        var conflict = Assert.IsAssignableFrom<ObjectResult>(
            await off.Preview(new MemoryGraphAdminController.PreviewRequest("I live in Lisbon", null), Ct));
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Equal(
            "extraction_disabled_by_policy",
            JsonSerializer.SerializeToElement(conflict.Value, Web).GetProperty("code").GetString());
        Assert.Equal(0, offExtractor.Calls);
    }
}
