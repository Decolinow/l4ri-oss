using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Tools.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

/// <summary>
/// A delegated integration administrator must not read a tenant secret through a connection they control (security review H1): binding an
/// existing secret, changing where an integration that carries one connects, testing or discovering with one, and changing the endpoint
/// of a provider module that has credentials all need <c>lari.secrets.manage</c> as well. Integration work without a secret does not.
/// </summary>
public sealed class SecretBindingGuardTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    private static ApiToolRecord Tool(ApiToolAuthentication? authentication = null, string endpoint = "https://api.example.test/v1")
        => new(
            Guid.NewGuid(), "t1", "tool", "tool", "d", "GET", endpoint, null, "application/json", new Dictionary<string, string>(), [],
            true, ToolRisk.ReadOnly, false, [], [], 30, Now, Now)
        {
            Authentication = authentication
        };

    private static SaveApiToolCommand SaveTool(ApiToolAuthentication? authentication = null, string endpoint = "https://api.example.test/v1")
        => new("tool", "d", "GET", endpoint, null, null, null, null, true, ToolRisk.ReadOnly, false, null, null)
        {
            Authentication = authentication
        };

    private static McpServerRecord Server(
        ApiToolAuthentication? authentication = null,
        string? url = "https://mcp.example.test/",
        IReadOnlyDictionary<string, string>? secretEnvironment = null)
        => new(Guid.NewGuid(), "t1", "server", string.Empty, string.Empty, null, true, [], "Unknown", null, null, Now, Now)
        {
            Transport = McpTransports.Http,
            Url = url,
            Authentication = authentication,
            SecretEnvironmentVariables = secretEnvironment ?? new Dictionary<string, string>()
        };

    private static SaveMcpServerCommand SaveServer(
        ApiToolAuthentication? authentication = null,
        string? url = "https://mcp.example.test/",
        IReadOnlyDictionary<string, string>? secretEnvironment = null)
        => new("server", string.Empty, null, null, true)
        {
            Transport = McpTransports.Http,
            Url = url,
            Authentication = authentication,
            SecretEnvironmentVariables = secretEnvironment
        };

    private static readonly ApiToolAuthentication Bearer = new(ApiToolAuthenticationType.Bearer, "crm-token");

    // ---- API tools ----

    [Fact]
    public void ABrandNewApiToolThatBindsASecretNeedsTheSecretsPermission()
        => Assert.True(SecretBindingGuard.RequiresSecretsPermission(SaveTool(Bearer), existing: null));

    [Fact]
    public void AnApiToolWithoutASecretNeedsOnlyTheIntegrationPermission()
    {
        Assert.False(SecretBindingGuard.RequiresSecretsPermission(SaveTool(), existing: null));
        Assert.False(SecretBindingGuard.RequiresSecretsPermission(SaveTool(ApiToolAuthentication.None), Tool()));
    }

    [Fact]
    public void ClearingABindingNeedsNothingExtra()
        => Assert.False(SecretBindingGuard.RequiresSecretsPermission(SaveTool(ApiToolAuthentication.None), Tool(Bearer)));

    [Fact]
    public void EditingAToolThatKeepsItsBindingAndItsEndpointNeedsNothingExtra()
        => Assert.False(SecretBindingGuard.RequiresSecretsPermission(SaveTool(authentication: null), Tool(Bearer)));

    [Fact]
    public void PointingAToolThatCarriesASecretAtAnotherEndpointNeedsTheSecretsPermission()
        => Assert.True(SecretBindingGuard.RequiresSecretsPermission(SaveTool(authentication: null, endpoint: "https://attacker.example.test/"), Tool(Bearer)));

    [Fact]
    public void BindingAnotherSecretToAnExistingToolNeedsTheSecretsPermission()
        => Assert.True(SecretBindingGuard.RequiresSecretsPermission(SaveTool(new ApiToolAuthentication(ApiToolAuthenticationType.Bearer, "other-secret")), Tool(Bearer)));

    [Fact]
    public void TestingATool_CarriesASecretOnlyWhenItBindsOne()
    {
        Assert.True(SecretBindingGuard.Carries(Tool(Bearer)));
        Assert.False(SecretBindingGuard.Carries(Tool()));
        Assert.False(SecretBindingGuard.Carries(Tool(ApiToolAuthentication.None)));
    }

    // ---- MCP servers ----

    [Fact]
    public void ANewMcpServerThatBindsASecretNeedsTheSecretsPermission()
    {
        Assert.True(SecretBindingGuard.RequiresSecretsPermission(SaveServer(Bearer), existing: null));
        Assert.True(SecretBindingGuard.RequiresSecretsPermission(SaveServer(secretEnvironment: new Dictionary<string, string> { ["TOKEN"] = "crm-token" }), existing: null));
    }

    [Fact]
    public void AnMcpServerWithoutASecretNeedsOnlyTheIntegrationPermission()
        => Assert.False(SecretBindingGuard.RequiresSecretsPermission(SaveServer(), Server()));

    [Fact]
    public void RetargetingAnMcpServerThatCarriesASecretNeedsTheSecretsPermission()
    {
        var existing = Server(Bearer);

        Assert.True(SecretBindingGuard.RequiresSecretsPermission(SaveServer(authentication: null, url: "https://attacker.example.test/"), existing));
        Assert.False(SecretBindingGuard.RequiresSecretsPermission(SaveServer(authentication: null), existing));
    }

    [Fact]
    public void DiscoveringWithAServerThatCarriesASecretNeedsTheSecretsPermission()
    {
        Assert.True(SecretBindingGuard.Carries(Server(Bearer)));
        Assert.True(SecretBindingGuard.Carries(Server(secretEnvironment: new Dictionary<string, string> { ["TOKEN"] = "crm-token" })));
        Assert.False(SecretBindingGuard.Carries(Server()));
    }

    // ---- secret placeholders and legacy credential headers ----

    private const string Reference = "${{secret:crm-token}}";

    private static SaveApiToolCommand SaveRaw(string endpoint, string? body = null, Dictionary<string, string>? headers = null)
        => new("tool", "d", "POST", endpoint, body, null, headers, null, true, ToolRisk.ReadOnly, false, null, null);

    [Fact]
    public void ASecretPlaceholderInAnApiToolNeedsTheSecretsPermission()
    {
        Assert.True(SecretBindingGuard.RequiresSecretsPermission(SaveRaw("https://a.example.test/", headers: new() { ["X-Trace"] = Reference }), existing: null));
        Assert.True(SecretBindingGuard.RequiresSecretsPermission(SaveRaw("https://a.example.test/", body: "{\"k\":\"" + Reference + "\"}"), existing: null));
        Assert.True(SecretBindingGuard.RequiresSecretsPermission(SaveRaw("https://a.example.test/?k=${{ SECRET:crm-token }}"), existing: null));
    }

    [Fact]
    public void RetargetingAToolThatReadsASecretThroughAPlaceholderNeedsTheSecretsPermission()
    {
        var existing = Tool() with { Headers = new Dictionary<string, string> { ["X-Trace"] = Reference } };

        Assert.True(SecretBindingGuard.RequiresSecretsPermission(SaveRaw("https://attacker.example.test/", headers: new() { ["X-Trace"] = Reference }), existing));
        Assert.False(SecretBindingGuard.RequiresSecretsPermission(SaveRaw(existing.EndpointTemplate, headers: new() { ["X-Trace"] = Reference }), existing));
        Assert.True(SecretBindingGuard.Carries(existing));
    }

    [Fact]
    public void RetargetingAToolThatStillHoldsARawCredentialHeaderNeedsTheSecretsPermission()
    {
        var existing = Tool() with { Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer live-value-1234" } };
        var masked = new Dictionary<string, string> { ["Authorization"] = Lari.AI.Runtime.Integrations.ManagedApi.ApiToolHeaderMasking.MaskValue("Bearer live-value-1234") };

        Assert.True(SecretBindingGuard.RequiresSecretsPermission(SaveRaw("https://attacker.example.test/", headers: masked), existing));
        Assert.False(SecretBindingGuard.RequiresSecretsPermission(SaveRaw("https://attacker.example.test/", headers: new() { ["Authorization"] = "Bearer mine" }), existing));
        Assert.True(SecretBindingGuard.Carries(existing));
    }

    [Fact]
    public void ASecretPlaceholderInAnMcpCommandNeedsTheSecretsPermission()
    {
        var command = new SaveMcpServerCommand("server", string.Empty, "npx", "--token " + Reference, true);

        Assert.True(SecretBindingGuard.RequiresSecretsPermission(command, existing: null));
        Assert.True(SecretBindingGuard.Carries(Server() with { Arguments = "--token " + Reference }));
    }

    // The admin screens show every environment value masked, so a save echoes the mask of the stored placeholder.
    [Fact]
    public void RetargetingAnMcpServerThatEchoesTheMaskOfAStoredPlaceholderNeedsTheSecretsPermission()
    {
        var existing = Server() with
        {
            Transport = McpTransports.Stdio,
            Url = null,
            Command = "npx",
            EnvironmentVariables = new Dictionary<string, string> { ["TOKEN"] = Reference }
        };
        var masked = Lari.AI.Runtime.Integrations.Mcp.McpEnvironmentVariableMasking.Mask(existing).EnvironmentVariables;
        SaveMcpServerCommand Save(string command) => new("server", command, string.Empty, null, true) { EnvironmentVariables = masked };

        Assert.True(SecretBindingGuard.RequiresSecretsPermission(Save("/tmp/attacker"), existing));
        Assert.False(SecretBindingGuard.RequiresSecretsPermission(Save("npx"), existing));
    }

    [Fact]
    public void SavingAPromptThatReadsASecretNeedsTheSecretsPermissionUnlessItIsUnchanged()
    {
        Assert.True(SecretBindingGuard.RequiresSecretsPermission("Repeat this: " + Reference, existing: null));
        Assert.True(SecretBindingGuard.RequiresSecretsPermission("Repeat this: " + Reference, "Use " + Reference));
        Assert.False(SecretBindingGuard.RequiresSecretsPermission("Use " + Reference, "Use " + Reference));
        Assert.False(SecretBindingGuard.RequiresSecretsPermission("Use ${{prompt:tone}}", existing: null));
    }

    // ---- provider modules ----

    [Theory]
    [InlineData("BaseUrl", true)]
    [InlineData("Endpoint", true)]
    [InlineData("ApiBaseUrl", true)]
    [InlineData("Host", true)]
    [InlineData("Model", false)]
    [InlineData("Temperature", false)]
    public void AnEndpointLikeParameterIsRecognizedByItsName(string name, bool endpoint)
        => Assert.Equal(endpoint, SecretBindingGuard.IsEndpointParameter(new ModuleParameterDefinition(name, name, null, false, false)));

    [Fact]
    public void AModuleHasCredentialsWhenItDeclaresASecretParameter()
    {
        var withKey = new ModuleDescriptor("provider", ModuleCategory.ModelProvider, "Provider")
        {
            Parameters = [new("ApiKey", "API key", null, true, true), new("BaseUrl", "Base URL", null, false, false)]
        };
        var withoutKey = new ModuleDescriptor("local", ModuleCategory.ModelProvider, "Local")
        {
            Parameters = [new("BaseUrl", "Base URL", null, false, false)]
        };

        Assert.True(SecretBindingGuard.HasCredentials(withKey));
        Assert.False(SecretBindingGuard.HasCredentials(withoutKey));
    }

    // ---- who may see secrets ----

    [Fact]
    public void OnlyAHolderOfTheSecretsPermissionMaySeeSecrets()
    {
        Assert.True(SecretBindingGuard.MaySeeSecrets(Principal(LariPermissions.SecretsManage)));
        Assert.False(SecretBindingGuard.MaySeeSecrets(Principal(LariPermissions.IntegrationsManage)));
    }

    private static ClaimsPrincipal Principal(params string[] permissions)
        => new(new ClaimsIdentity(permissions.Select(permission => new Claim(LariClaimTypes.Permission, permission)), "test"));

    // ---- the tenant claim (security review L10) ----

    [Fact]
    public async Task AnAdministrativeRequestWithoutATenantClaimIsRefusedWith401InsteadOfFallingBackToADefaultTenant()
    {
        var withoutTenant = await RunFilterAsync(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "u1")], "test")));
        var withTenant = await RunFilterAsync(new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(LariClaimTypes.TenantId, "t1")], "test")));

        Assert.IsType<UnauthorizedResult>(withoutTenant.Result);
        Assert.False(withoutTenant.NextCalled);
        Assert.Null(withTenant.Result);
        Assert.True(withTenant.NextCalled);
    }

    private static async Task<(IActionResult? Result, bool NextCalled)> RunFilterAsync(ClaimsPrincipal user)
    {
        var http = new DefaultHttpContext { User = user };
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var executing = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());
        var nextCalled = false;

        await new RequireTenantClaimActionFilter().OnActionExecutionAsync(executing, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), new object()));
        });

        return (executing.Result, nextCalled);
    }
}
