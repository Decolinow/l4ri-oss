using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Modules.Ports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiBootstrapJourneyTests
{
    private const string Password = "Valid-password-42!";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task HostBootsWithFreshModuleStore_AndSeedsConfiguredDefaultAgent()
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["DefaultAgent:ChatClientName"] = "core-test-provider",
                ["DefaultAgent:ModelId"] = "core-test-model"
            }
        };
        using var client = factory.CreateClient();

        var agents = await factory.Services.GetRequiredService<IAgentRegistry>()
            .ListAsync("default", TestContext.Current.CancellationToken);

        Assert.Contains(agents, agent => agent.Name == "DefaultAgent");
    }

    [Fact]
    public async Task HostSeedsAnAutomaticDefaultAgentWithoutConfiguredProvider()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();

        var agents = await factory.Services.GetRequiredService<IAgentRegistry>()
            .ListAsync("default", TestContext.Current.CancellationToken);

        // No DefaultAgent:ChatClientName: the agent pins no provider, it follows the configured ones at run time.
        var defaultAgent = Assert.Single(agents, agent => agent.Kind == AgentKind.BuiltInDefaultOrchestrator);
        Assert.Equal(string.Empty, defaultAgent.ChatClientName);
        Assert.Equal(string.Empty, defaultAgent.ModelId);
    }

    [Fact]
    public async Task ADefaultAgentModelWithoutAName_StillPointsAtOpenRouter()
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?> { ["DefaultAgent:ModelId"] = "openai/gpt-4o-mini" }
        };
        using var client = factory.CreateClient();

        var agents = await factory.Services.GetRequiredService<IAgentRegistry>()
            .ListAsync("default", TestContext.Current.CancellationToken);

        var defaultAgent = Assert.Single(agents, agent => agent.Kind == AgentKind.BuiltInDefaultOrchestrator);
        Assert.Equal("OpenRouter", defaultAgent.ChatClientName);
        Assert.Equal("openai/gpt-4o-mini", defaultAgent.ModelId);
    }

    [Fact]
    public async Task HostConfiguredRequiredProviderParameters_AutoEnableOnlyForDefaultTenant()
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Modules:openrouter:ApiKey"] = "test-only-fake-key",
                ["Modules:openrouter:Model"] = "openai/gpt-4o-mini"
            }
        };
        using var client = factory.CreateClient();

        var enablementStore = factory.Services.GetRequiredService<IModuleEnablementStore>();
        var defaultTenant = await enablementStore.GetAsync(
            "default",
            "openrouter",
            cancellationToken: TestContext.Current.CancellationToken);
        var otherTenant = await enablementStore.GetAsync(
            "some-other-tenant",
            "openrouter",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(defaultTenant.IsEnabled);
        Assert.Equal("system", defaultTenant.UpdatedBy);
        Assert.False(otherTenant.IsEnabled);
    }

    [Fact]
    public async Task BootstrapLoginAndMe_ReturnCreatedAdministratorProfile()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();
        const string tenantId = "default";

        var bootstrap = await client.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new
            {
                tenantId,
                userName = "core-admin",
                email = "core-admin@example.test",
                displayName = "Core Administrator",
                password = Password
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, bootstrap.StatusCode);

        var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { tenantId, identifier = "core-admin", password = Password },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginPayload = await login.Content.ReadFromJsonAsync<LoginResult>(
            JsonOptions,
            TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(loginPayload?.AccessToken));
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", loginPayload!.AccessToken);

        using var meResponse = await client.GetAsync(
            "/api/auth/me",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, meResponse.StatusCode);
        var meBody = await meResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var meJson = JsonDocument.Parse(meBody);
        Assert.False(meJson.RootElement.TryGetProperty("password", out _));
        Assert.False(meJson.RootElement.TryGetProperty("passwordHash", out _));
        Assert.False(meJson.RootElement.TryGetProperty("mfaSecret", out _));
        var me = JsonSerializer.Deserialize<MeResult>(meBody, JsonOptions);

        Assert.Equal(tenantId, me!.TenantId);
        Assert.False(string.IsNullOrWhiteSpace(me.UserId));
        Assert.Equal("core-admin@example.test", me.Email);
        Assert.Contains("Administrator", me.Roles);
        Assert.Contains(LariPermissions.TenantsManage, me.Permissions);
        Assert.Contains(LariPermissions.PlatformView, me.Permissions);
    }

    [Fact]
    public async Task BootstrapTwiceForSameTenant_ReturnsConflict()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();
        var request = new
        {
            tenantId = "default",
            userName = "core-admin",
            email = "core-admin@example.test",
            displayName = "Core Administrator",
            password = Password
        };

        var first = await client.PostAsJsonAsync(
            "/api/auth/bootstrap",
            request,
            TestContext.Current.CancellationToken);
        var second = await client.PostAsJsonAsync(
            "/api/auth/bootstrap",
            request,
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task BootstrapForTenantOutsideAllowlist_ReturnsForbidden()
    {
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Authentication:TenantBootstrapAllowlist"] = "another-tenant"
            }
        };
        using var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new
            {
                tenantId = "not-allowed",
                userName = "core-admin",
                email = "core-admin@example.test",
                displayName = "Core Administrator",
                password = Password
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        using var allowed = await client.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new
            {
                tenantId = "another-tenant",
                userName = "core-admin",
                email = "core-admin@example.test",
                displayName = "Core Administrator",
                password = Password
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
    }

    [Fact]
    public async Task LoginWithWrongPassword_ReturnsUnauthorized()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();
        const string tenantId = "default";
        var bootstrap = await client.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new
            {
                tenantId,
                userName = "core-admin",
                email = "core-admin@example.test",
                displayName = "Core Administrator",
                password = Password
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, bootstrap.StatusCode);

        var response = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { tenantId, identifier = "core-admin", password = "wrong-password" },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task LoginWithTenantDifferentFromFirstTenantOverHttp_ReturnsUnauthorized()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        using var client = factory.CreateClient();

        using var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new
            {
                tenantId = "another-tenant",
                identifier = tenant.UserName,
                password = Password
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
    }

    private sealed record LoginResult(string AccessToken);
    private sealed record MeResult(
        string UserId,
        string TenantId,
        string Email,
        IReadOnlyList<string> Roles,
        IReadOnlyList<string> Permissions);
}
