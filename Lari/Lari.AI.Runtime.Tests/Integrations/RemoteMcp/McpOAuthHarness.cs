using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations.Mcp.OAuth;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Lari.AI.Testing.FakeOAuth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Runtime.Tests.Integrations.RemoteMcp;

/// <summary>
/// The OAuth sign-in of remote MCP servers wired the way a host wires it (the real services over in-memory stores) against the
/// fake authorization server, which is also the protected MCP server.
/// </summary>
internal sealed class McpOAuthHarness : IAsyncDisposable
{
    public const string Tenant = "tenant-a";
    public const string Admin = "admin-1";

    private McpOAuthHarness(FakeOAuthServer fake, ServiceProvider services)
    {
        Fake = fake;
        Services = services;
    }

    public FakeOAuthServer Fake { get; }

    public ServiceProvider Services { get; }

    public McpOAuthFlowService Flow => Services.GetRequiredService<McpOAuthFlowService>();

    public McpOAuthTokenService Tokens => Services.GetRequiredService<McpOAuthTokenService>();

    public IMcpOAuthStore Store => Services.GetRequiredService<IMcpOAuthStore>();

    public IIntegrationManagementService Management => Services.GetRequiredService<IIntegrationManagementService>();

    public ISecretStore Secrets => Services.GetRequiredService<ISecretStore>();

    public ISecurityAuditStore Audit => Services.GetRequiredService<ISecurityAuditStore>();

    public static McpOAuthHarness Create(
        FakeOAuthServer fake, Action<Dictionary<string, string?>>? configure = null, Action<IServiceCollection>? configureServices = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["LARI_ENCRYPTION_KEY"] = "test-key-with-more-than-thirty-two-characters",
            ["Lari:Runtime:Mcp:AllowedHosts"] = fake.Host,
            ["Lari:Runtime:Mcp:AllowInsecureLoopback"] = "true",
            ["Lari:Runtime:Mcp:OAuth:Enabled"] = "true",
            ["Lari:Runtime:Mcp:OAuth:AllowedAuthorizationServerHosts"] = fake.Host,
            ["Lari:Runtime:Mcp:OAuth:PublicBaseUrl"] = "http://127.0.0.1:5173",
            ["Lari:Runtime:Mcp:OAuth:AllowDynamicRegistration"] = "true"
        };
        configure?.Invoke(settings);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IIntegrationCatalogStore, InMemoryIntegrationCatalogStore>();
        services.AddSingleton<ISecretStore, InMemorySecretStore>();
        services.AddSingleton<ISecretEncryptionService, AesEncryptionService>();
        services.AddSingleton<ISecurityAuditStore, InMemorySecurityAuditStore>();
        configureServices?.Invoke(services);
        services.AddLariCoreIntegrationManagementServices(configuration);
        return new McpOAuthHarness(fake, services.BuildServiceProvider());
    }

    public async Task<McpServerRecord> SaveServerAsync(
        string name,
        string transport = "http",
        string? scopes = null,
        string? clientId = null,
        string? clientSecretKey = null,
        string? url = null,
        McpOAuthConnectionMode? connectionMode = null)
        => await Management.CreateMcpServerAsync(
            Tenant,
            new SaveMcpServerCommand(name, string.Empty, null, null, true)
            {
                Transport = transport,
                Url = url ?? (transport == "sse" ? Fake.SseUrl : Fake.McpUrl),
                OAuth = new McpOAuthSettings(
                    clientId,
                    clientSecretKey,
                    scopes,
                    string.IsNullOrWhiteSpace(clientId) ? McpOAuthRegistrationMode.Auto : McpOAuthRegistrationMode.PreRegistered)
                {
                    ConnectionMode = connectionMode
                }
            },
            CancellationToken.None);

    /// <summary>Saves the server again with the same OAuth settings and the given connection mode (<c>null</c>: not named).</summary>
    public async Task<McpServerRecord> UpdateModeAsync(Guid serverId, McpOAuthConnectionMode? mode)
    {
        var server = await ServerAsync(serverId);
        return (await Management.UpdateMcpServerAsync(
            serverId,
            Tenant,
            new SaveMcpServerCommand(server.Name, string.Empty, null, null, true)
            {
                Transport = server.Transport,
                Url = server.Url,
                OAuth = server.OAuth! with { ConnectionMode = mode }
            },
            CancellationToken.None))!;
    }

    /// <summary>Authorize, play the browser, complete the callback. Returns the connected status.</summary>
    public async Task<McpOAuthStatusView> ConnectAsync(Guid serverId, string? scopes = null, string userId = Admin)
    {
        var (state, code, iss) = await AuthorizeAndApproveAsync(serverId, scopes, userId);
        return await Flow.CompleteAsync(
            Tenant, userId, new McpOAuthCallbackRequest(code, state, iss, null, null), null, CancellationToken.None);
    }

    public async Task<(string State, string Code, string? Iss)> AuthorizeAndApproveAsync(Guid serverId, string? scopes = null, string userId = Admin)
    {
        var started = await Flow.AuthorizeAsync(Tenant, userId, serverId, scopes, CancellationToken.None);
        var query = FakeOAuthServer.QueryOf(await FakeOAuthServer.ApproveAsync(started.AuthorizationUrl));
        return (query["state"], query.GetValueOrDefault("code") ?? string.Empty, query.GetValueOrDefault("iss"));
    }

    public async Task<McpServerRecord> ServerAsync(Guid serverId)
        => (await Services.GetRequiredService<IIntegrationCatalogStore>().GetMcpServerAsync(serverId, Tenant, CancellationToken.None))!;

    public async Task<McpOAuthConnection?> ConnectionAsync(Guid serverId)
        => await Store.GetConnectionAsync(Tenant, serverId, McpOAuthTokenService.SubjectFor(Tenant), CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        await Fake.DisposeAsync();
    }
}
