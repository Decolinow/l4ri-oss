using Lari.AI.Runtime.Security;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Integrations;
using Lari.AI.Runtime.Integrations.Application;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Lari.AI.Runtime.Integrations.Mcp;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>The admin API for MCP servers with the <c>http</c> and <c>sse</c> transports: request shape and the clear 400s.</summary>
public sealed class IntegrationsAdminMcpRemoteTests
{
    private const string Tenant = "tenant-a";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText)
            => (Convert.ToBase64String(Encoding.UTF8.GetBytes("enc:" + plainText)), "iv");

        public string Decrypt(string encryptedValue, string iv)
            => Encoding.UTF8.GetString(Convert.FromBase64String(encryptedValue))["enc:".Length..];
    }

    private static async Task<(IntegrationsAdminController Controller, InMemoryIntegrationCatalogStore Catalog)> CreateAsync(bool allowHost, bool holdsSecrets = true)
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var store = new InMemorySecretStore();
        var encryption = new FakeEncryption();
        var secrets = new IntegrationSecrets(store, encryption);
        var (cipher, iv) = encryption.Encrypt("fake-controller-secret");
        var now = DateTimeOffset.UtcNow;
        await store.UpsertAsync(new SecretRecord(Tenant, "remote-key", cipher, iv, now, now), Ct);
        var factory = new McpRemoteClientFactory(
            new McpRemoteOptions { AllowedHosts = allowHost ? ["mcp.example.com"] : [] }, secrets);
        var management = new DefaultIntegrationManagementService(catalog, secrets: secrets, mcpRemote: factory);
        var controller = new IntegrationsAdminController(catalog, management, new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient())))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        holdsSecrets
                            ? [new Claim(LariClaimTypes.TenantId, Tenant), new Claim(LariClaimTypes.Permission, LariPermissions.SecretsManage)]
                            : [new Claim(LariClaimTypes.TenantId, Tenant)],
                        "test"))
                }
            }
        };
        return (controller, catalog);
    }

    private static SaveMcpServerRequest Parse(string json)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return JsonSerializer.Deserialize<SaveMcpServerRequest>(json, options)!;
    }

    [Fact]
    public void RequestForARemoteServer_NeedsNoCommand_AndCarriesUrlAndAuthentication()
    {
        var request = Parse(
            """{"name":"Docs","transport":"http","url":"https://mcp.example.com/mcp","isEnabled":true,"authentication":{"type":"Bearer","secretKey":"remote-key"}}""");

        var command = request.ToCommand();

        Assert.Equal(string.Empty, command.Command);
        Assert.Equal("http", command.Transport);
        Assert.Equal("https://mcp.example.com/mcp", command.Url);
        Assert.Equal(ApiToolAuthenticationType.Bearer, command.Authentication!.Type);
        Assert.Equal("remote-key", command.Authentication.SecretKey);
    }

    [Fact]
    public async Task Create_ARemoteServer_Succeeds_AndTheResponseCarriesTheUrlAndOnlyTheSecretKey()
    {
        var (controller, catalog) = await CreateAsync(allowHost: true);

        var result = await controller.CreateMcpServer(
            Parse("""{"name":"Docs","transport":"sse","url":"https://mcp.example.com/sse","isEnabled":true,"authentication":{"type":"ApiKey","secretKey":"remote-key","headerName":"X-Api-Key"}}"""),
            Ct);

        var created = Assert.IsType<CreatedAtActionResult>(result);
        var server = Assert.IsType<McpServerRecord>(created.Value);
        Assert.Equal("sse", server.Transport);
        Assert.Equal("remote-key", server.Authentication!.SecretKey);
        Assert.DoesNotContain("fake-controller-secret", JsonSerializer.Serialize(server));
        Assert.Single(await catalog.ListMcpServersAsync(Tenant, Ct));
    }

    [Fact]
    public async Task Create_BindingASecret_NeedsTheSecretsPermissionAsWellAsTheIntegrationOne()
    {
        var (controller, catalog) = await CreateAsync(allowHost: true, holdsSecrets: false);

        var result = await controller.CreateMcpServer(
            Parse("""{"name":"Docs","transport":"sse","url":"https://mcp.example.com/sse","isEnabled":true,"authentication":{"type":"Bearer","secretKey":"remote-key"}}"""),
            Ct);

        var refused = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(403, refused.StatusCode);
        Assert.Contains(LariPermissions.SecretsManage, JsonSerializer.Serialize(refused.Value));
        Assert.Empty(await catalog.ListMcpServersAsync(Tenant, Ct));
    }

    [Fact]
    public async Task Create_ARemoteServerWithoutASecret_NeedsOnlyTheIntegrationPermission()
    {
        var (controller, catalog) = await CreateAsync(allowHost: true, holdsSecrets: false);

        var result = await controller.CreateMcpServer(
            Parse("""{"name":"Docs","transport":"sse","url":"https://mcp.example.com/sse","isEnabled":true}"""),
            Ct);

        Assert.IsType<CreatedAtActionResult>(result);
        Assert.Single(await catalog.ListMcpServersAsync(Tenant, Ct));
    }

    [Theory]
    [InlineData("""{"name":"A","transport":"http","isEnabled":true}""", "needs a URL")]
    [InlineData("""{"name":"A","transport":"http","command":"npx","url":"https://mcp.example.com/mcp","isEnabled":true}""", "takes no command")]
    [InlineData("""{"name":"A","command":"npx","url":"https://mcp.example.com/mcp","isEnabled":true}""", "takes no URL")]
    [InlineData("""{"name":"A","transport":"http","url":"https://other.example.org/mcp","isEnabled":true}""", "Lari:Runtime:Mcp:AllowedHosts")]
    [InlineData("""{"name":"A","transport":"http","url":"http://mcp.example.com/mcp","isEnabled":true}""", "https")]
    [InlineData("""{"name":"A","transport":"http","url":"https://mcp.example.com/mcp","isEnabled":true,"authentication":{"type":"Basic","secretKey":"remote-key","username":"u"}}""", "bearer and API key")]
    [InlineData("""{"name":"A","transport":"http","url":"https://mcp.example.com/mcp","isEnabled":true,"authentication":{"type":"Bearer","secretKey":"missing"}}""", "does not exist")]
    [InlineData("""{"name":"A","transport":"carrier-pigeon","url":"https://mcp.example.com/mcp","isEnabled":true}""", "not supported")]
    public async Task Create_InvalidRemoteDefinitions_Answer400WithAMessage(string body, string expected)
    {
        var (controller, catalog) = await CreateAsync(allowHost: true);

        var result = await controller.CreateMcpServer(Parse(body), Ct);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains(expected, JsonSerializer.Serialize(bad.Value));
        Assert.Empty(await catalog.ListMcpServersAsync(Tenant, Ct));
    }

    [Fact]
    public async Task Create_ARemoteServer_Is400WhenTheOperatorAllowsNoHost()
    {
        var (controller, _) = await CreateAsync(allowHost: false);

        var result = await controller.CreateMcpServer(
            Parse("""{"name":"A","transport":"http","url":"https://mcp.example.com/mcp","isEnabled":true}"""), Ct);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("not enabled", JsonSerializer.Serialize(bad.Value));
    }

    [Fact]
    public async Task Discover_AHostThePolicyRejects_Is400AndNamesTheSetting()
    {
        var (controller, catalog) = await CreateAsync(allowHost: true);
        var now = DateTimeOffset.UtcNow;
        var record = new McpServerRecord(Guid.CreateVersion7(), Tenant, "Odd", string.Empty, string.Empty, null, true, [], "NotDiscovered", null, null, now, now)
        {
            Transport = "http",
            Url = "https://not-listed.example.org/mcp"
        };
        await catalog.UpsertMcpServerAsync(record, Ct);

        var result = await controller.DiscoverMcpTools(record.Id, Ct);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("Lari:Runtime:Mcp:AllowedHosts", JsonSerializer.Serialize(bad.Value));
    }
}
