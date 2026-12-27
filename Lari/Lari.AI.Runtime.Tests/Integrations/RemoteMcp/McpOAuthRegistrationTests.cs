using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations.Mcp.OAuth;
using Lari.AI.Testing.FakeOAuth;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Integrations.RemoteMcp;

/// <summary>The dynamic client registration across replicas, and the deletion of a registration the host no longer uses.</summary>
public sealed class McpOAuthRegistrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Tenant => McpOAuthHarness.Tenant;

    private static string TenantSubject => McpOAuthTokenService.SubjectFor(McpOAuthHarness.Tenant);

    private static McpOAuthHarness Managed(bool secret = false, Action<IServiceCollection>? services = null)
        => McpOAuthHarness.Create(
            new FakeOAuthServer { RegistrationIssuesManagementToken = true, RegistrationIssuesSecret = secret },
            configureServices: services);

    private static async Task<bool> SecretExistsAsync(McpOAuthHarness h, string key)
        => await h.Secrets.GetAsync(Tenant, key, Ct) is not null;

    // Makes the stored registration one for another callback address, as after a change of PublicBaseUrl.
    private static async Task ChangeRegisteredCallbackAsync(McpOAuthHarness h, Guid serverId)
        => await h.Store.UpsertConnectionAsync(
            (await h.ConnectionAsync(serverId))! with { RegisteredRedirectUri = "https://old.example.test/oauth/mcp/callback" }, Ct);

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }

    [Fact]
    public async Task TheSpacingOfRegistrations_IsSharedByReplicasThatShareTheStore()
    {
        var store = new InMemoryMcpOAuthStore();
        var catalog = new InMemoryIntegrationCatalogStore();
        void Share(IServiceCollection services)
        {
            services.AddSingleton<IMcpOAuthStore>(store);
            services.AddSingleton<IIntegrationCatalogStore>(catalog);
        }

        await using var first = McpOAuthHarness.Create(new FakeOAuthServer(), configureServices: Share);
        await using var second = McpOAuthHarness.Create(
            new FakeOAuthServer(),
            s =>
            {
                s["Lari:Runtime:Mcp:AllowedHosts"] = first.Fake.Host;
                s["Lari:Runtime:Mcp:OAuth:AllowedAuthorizationServerHosts"] = first.Fake.Host;
            },
            Share);
        var server = await first.SaveServerAsync("replicas");
        await first.Flow.AuthorizeAsync(Tenant, McpOAuthHarness.Admin, server.Id, null, Ct);
        await store.DeleteConnectionAsync(Tenant, server.Id, TenantSubject, Ct);

        var refused = await Assert.ThrowsAsync<McpOAuthException>(
            () => second.Flow.AuthorizeAsync(Tenant, McpOAuthHarness.Admin, server.Id, null, Ct));

        Assert.Contains("a moment ago", refused.Message, StringComparison.Ordinal);
        Assert.Equal(1, first.Fake.RegistrationCount);
    }

    [Fact]
    public async Task ANewRegistration_DeletesTheOldClientAtTheAuthorizationServer()
    {
        var clock = new Clock();
        await using var h = Managed(secret: true, services: s => s.AddSingleton<TimeProvider>(clock));
        var server = await h.SaveServerAsync("again");
        await h.Flow.AuthorizeAsync(Tenant, McpOAuthHarness.Admin, server.Id, null, Ct);
        var old = (await h.ConnectionAsync(server.Id))!.ClientId!;
        await ChangeRegisteredCallbackAsync(h, server.Id);
        clock.Offset = TimeSpan.FromMinutes(2);

        await h.Flow.AuthorizeAsync(Tenant, McpOAuthHarness.Admin, server.Id, null, Ct);

        Assert.NotEqual(old, (await h.ConnectionAsync(server.Id))!.ClientId);
        Assert.Equal([old], h.Fake.DeletedClients);
        Assert.True(await SecretExistsAsync(h, McpOAuthSecretKeys.Client(server.Id)));
        Assert.True(await SecretExistsAsync(h, McpOAuthSecretKeys.Registration(server.Id)));
    }

    [Fact]
    public async Task ANewRegistration_KeepsTheOldClientWhileAnotherConnectionStillUsesIt()
    {
        var clock = new Clock();
        await using var h = Managed(services: s => s.AddSingleton<TimeProvider>(clock));
        var server = await h.SaveServerAsync("shared");
        await h.Flow.AuthorizeAsync(Tenant, McpOAuthHarness.Admin, server.Id, null, Ct);
        var registration = (await h.ConnectionAsync(server.Id))!;
        await h.Store.UpsertConnectionAsync(
            registration with { Subject = "user:someone", RegistrationClientUri = null, TokenSecretKey = "mcp-oauth/someone" }, Ct);
        await ChangeRegisteredCallbackAsync(h, server.Id);
        clock.Offset = TimeSpan.FromMinutes(2);

        await h.Flow.AuthorizeAsync(Tenant, McpOAuthHarness.Admin, server.Id, null, Ct);

        Assert.Empty(h.Fake.DeletedClients);
    }

    [Fact]
    public async Task DisconnectingAConfidentialClient_DeletesItAtTheAuthorizationServerAndItsSecrets()
    {
        await using var h = Managed(secret: true);
        var server = await h.SaveServerAsync("confidential");
        await h.ConnectAsync(server.Id);
        var client = (await h.ConnectionAsync(server.Id))!.ClientId!;

        await h.Flow.DisconnectAsync(Tenant, McpOAuthHarness.Admin, server.Id, Ct);

        Assert.Equal([client], h.Fake.DeletedClients);
        Assert.False(await SecretExistsAsync(h, McpOAuthSecretKeys.Client(server.Id)));
        Assert.False(await SecretExistsAsync(h, McpOAuthSecretKeys.Registration(server.Id)));
    }

    [Fact]
    public async Task AKeptPublicClient_IsDeletedOnlyWhenTheServerIsCleanedUp()
    {
        await using var h = Managed();
        var server = await h.SaveServerAsync("public");
        await h.ConnectAsync(server.Id);
        var client = (await h.ConnectionAsync(server.Id))!.ClientId!;

        await h.Flow.DisconnectAsync(Tenant, McpOAuthHarness.Admin, server.Id, Ct);
        Assert.Empty(h.Fake.DeletedClients);

        await h.Flow.CleanupServerAsync(Tenant, McpOAuthHarness.Admin, server, Ct);

        Assert.Equal([client], h.Fake.DeletedClients);
        Assert.False(await SecretExistsAsync(h, McpOAuthSecretKeys.Registration(server.Id)));
    }

    [Fact]
    public async Task ARefusedDeletionOfTheClient_DoesNotBlockTheLocalCleanup()
    {
        await using var h = Managed(secret: true);
        var server = await h.SaveServerAsync("refused");
        await h.ConnectAsync(server.Id);
        h.Fake.ClientDeletionStatus = 500;

        await h.Flow.DisconnectAsync(Tenant, McpOAuthHarness.Admin, server.Id, Ct);

        Assert.Null(await h.ConnectionAsync(server.Id));
        Assert.False(await SecretExistsAsync(h, McpOAuthSecretKeys.Registration(server.Id)));
    }
}
