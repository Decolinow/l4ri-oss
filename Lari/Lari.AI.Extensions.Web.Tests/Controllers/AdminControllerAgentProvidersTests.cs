using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Memory.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Retrieval.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Skills.Ports;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

public sealed class AdminControllerAgentProvidersTests
{
    [Fact]
    public async Task ListAgentProviders_WhenTheCatalogFails_ReportsTheCategoryAndKeepsTheConfiguredModel()
    {
        var error = new LariException(LariErrorCategory.Unauthorized, "Anthropic API returned HTTP 401.");
        error.Data["anthropic.request_id"] = "req_abc123";
        var controller = CreateController(new FailingModelClient(error));

        var result = await controller.ListAgentProviders(null, null, CancellationToken.None);

        var providers = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);
        var provider = Assert.Single(providers.EnumerateArray());
        Assert.Equal("Unauthorized", provider.GetProperty("error").GetProperty("category").GetString());
        Assert.Equal("req_abc123", provider.GetProperty("error").GetProperty("requestId").GetString());
        Assert.DoesNotContain("HTTP 401", provider.GetRawText());
        var model = Assert.Single(provider.GetProperty("models").EnumerateArray());
        Assert.Equal("claude-test", model.GetProperty("Id").GetString());
    }

    [Fact]
    public async Task ListAgentProviders_WhenTheCatalogWorks_ReportsNoErrorAndTheModelMetadata()
    {
        var controller = CreateController(new ListingClient(
            new LariModelInfo("claude-a", "Claude A", ContextLength: 1000,
                SupportedParameters: ["max_tokens"], Lifecycle: "deprecated",
                DeprecatedAt: new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
                Capabilities: new Dictionary<string, bool> { ["thinking.adaptive"] = true })));

        var result = await controller.ListAgentProviders(null, null, CancellationToken.None);

        var provider = Assert.Single(JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value).EnumerateArray());
        Assert.Equal(JsonValueKind.Null, provider.GetProperty("error").ValueKind);
        var model = Assert.Single(provider.GetProperty("models").EnumerateArray());
        Assert.Equal("deprecated", model.GetProperty("lifecycle").GetString());
        Assert.True(model.GetProperty("capabilities").GetProperty("thinking.adaptive").GetBoolean());
    }

    [Theory]
    [InlineData("bogus", null, "Unknown agent execution type.")]
    [InlineData("codex,lari", null, "Unknown agent execution type.")]
    [InlineData(null, "p1", "executionProfileId requires a CLI executionKind.")]
    [InlineData("lari", "p1", "executionProfileId requires a CLI executionKind.")]
    public async Task ListAgentProviders_WithInvalidParameters_ReturnsBadRequestWithoutReadingTheCatalog(string? kind, string? profile, string message)
    {
        var chatClients = new Mock<IChatClientProvider>(MockBehavior.Strict);
        var controller = CreateController(new ListingClient(), chatClients: chatClients);

        var result = await controller.ListAgentProviders(kind, profile, CancellationToken.None);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains(message, JsonSerializer.Serialize(bad.Value));
        chatClients.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ListAgentProviders_ForACliKind_ListsOnlyThisTenantsEnabledConnectionsAndNoSecrets()
    {
        // Two tenants use the same profile id; each sees only its own connections. A disabled profile and a disabled
        // connection are omitted. Executable, endpoint and credentials are not part of the projection.
        var catalog = new CliExecutionCatalog(
        [
            Profile("codex-default", "tenant-a", "codex", true,
                Connection("main", "openai", true, "gpt-a"), Connection("off", "openai", false, "gpt-off")),
            Profile("codex-default", "tenant-b", "codex", true, Connection("main", "openai", true, "gpt-b")),
            Profile("claude-default", "tenant-a", "claude-code", true, Connection("anthropic-main", "anthropic", true, "claude-x")),
            Profile("codex-disabled", "tenant-a", "codex", false, Connection("main", "openai", true, "gpt-z"))
        ]);
        var chatClients = new Mock<IChatClientProvider>(MockBehavior.Strict);
        var controller = CreateController(new ListingClient(), catalog, chatClients);

        var codex = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(
            await controller.ListAgentProviders(" Codex ", null, CancellationToken.None)).Value);
        var entry = Assert.Single(codex.EnumerateArray());
        Assert.Equal("main", entry.GetProperty("connectionId").GetString());
        Assert.Equal("codex-default", entry.GetProperty("executionProfileId").GetString());
        Assert.Equal("gpt-a", Assert.Single(entry.GetProperty("models").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal("2", controller.Response.Headers["X-Lari-Catalog-Version"].ToString());
        Assert.DoesNotContain("gpt-b", entry.GetRawText());

        var byProfile = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(
            await controller.ListAgentProviders("codex", "codex-default", CancellationToken.None)).Value);
        Assert.Single(byProfile.EnumerateArray());
        var otherKindProfile = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(
            await controller.ListAgentProviders("codex", "claude-default", CancellationToken.None)).Value);
        Assert.Empty(otherKindProfile.EnumerateArray());
        var disabledProfile = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(
            await controller.ListAgentProviders("codex", "codex-disabled", CancellationToken.None)).Value);
        Assert.Empty(disabledProfile.EnumerateArray());
        var claude = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(
            await controller.ListAgentProviders("claude-code", null, CancellationToken.None)).Value);
        Assert.Equal("anthropic-main", Assert.Single(claude.EnumerateArray()).GetProperty("name").GetString());

        // No provider module or remote model listing is called for a CLI kind.
        chatClients.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ListAgentProviders_ForALariKind_IsTheLegacyResponseWithTheVersionHeader()
    {
        var controller = CreateController(new ListingClient(new LariModelInfo("claude-a", "Claude A")));

        var unfiltered = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(
            await controller.ListAgentProviders(null, null, CancellationToken.None)).Value);
        Assert.False(controller.Response.Headers.ContainsKey("X-Lari-Catalog-Version"));
        var lari = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(
            await controller.ListAgentProviders("lari", null, CancellationToken.None)).Value);

        Assert.Equal(unfiltered, lari);
        Assert.Equal("2", controller.Response.Headers["X-Lari-Catalog-Version"].ToString());
    }

    private static CliExecutionProfile Profile(string id, string tenant, string kind, bool enabled, params CliProviderConnection[] connections)
        => new(id, tenant, kind, "rev-1", enabled, connections);

    private static CliProviderConnection Connection(string id, string provider, bool enabled, string model)
        => new(id, provider, "rev-1", enabled, [model]);

    private static AdminController CreateController(
        IChatClient client,
        CliExecutionCatalog? cliCatalog = null,
        Mock<IChatClientProvider>? chatClients = null)
    {
        var enablement = new Mock<IModuleEnablementStore>();
        enablement
            .Setup(store => store.ListAsync("tenant-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ModuleEnablementRecord("tenant-a", "anthropic", true, DateTimeOffset.UtcNow, "test")]);
        var registry = new Mock<IModuleRegistry>();
        registry.Setup(r => r.ListRegistered()).Returns(
        [
            new ModuleDescriptor("anthropic", ModuleCategory.ModelProvider, "Anthropic")
        ]);
        chatClients ??= new Mock<IChatClientProvider>();
        if (chatClients.Behavior != MockBehavior.Strict)
        {
            chatClients
                .Setup(provider => provider.GetClientAsync("anthropic", "tenant-a", It.IsAny<CancellationToken>()))
                .Returns(new ValueTask<IChatClient?>(client));
        }

        var controller = new AdminController(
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
            Mock.Of<IMemoryPolicyStore>(),
            Mock.Of<IMemoryAuditStore>(),
            Mock.Of<ISecurityAuditStore>(),
            Mock.Of<IUsageAnalyticsService>(),
            Mock.Of<IBudgetProgressService>(),
            enablement.Object,
            Mock.Of<IRagPolicyStore>(),
            Mock.Of<IMemoryPolicyTemplateStore>(),
            Mock.Of<IMemoryRankingPolicyStore>(),
            Mock.Of<ISkillCatalog>());
        var identity = new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, "tenant-a")], "test");
        var services = new ServiceCollection();
        if (cliCatalog is not null)
        {
            services.AddSingleton(cliCatalog);
        }

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity),
                RequestServices = services.BuildServiceProvider()
            }
        };
        return controller;
    }

    private abstract class StubClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null)
            => serviceType == typeof(ChatClientMetadata)
                ? new ChatClientMetadata("anthropic", null, "claude-test")
                : serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    private sealed class FailingModelClient(LariException error) : StubClient, ILariModelProvider
    {
        public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
            => throw error;
    }

    private sealed class ListingClient(params LariModelInfo[] models) : StubClient, ILariModelProvider
    {
        public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LariModelInfo>>(models);
    }
}
