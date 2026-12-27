using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Core.Integrations.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Integrations;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Lari.AI.Runtime.Integrations.Mcp;
using Lari.AI.Runtime.Integrations.Mcp.OAuth;
using Lari.AI.Runtime.Privacy;
using Lari.AI.Runtime.Security;
using Lari.AI.Testing.FakeOAuth;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Integrations.RemoteMcp;

/// <summary>The per-user connection mode of an OAuth MCP server: no user and no tenant ever acts with another one's token.</summary>
public sealed class McpOAuthPerUserTests
{
    private const string Tenant = McpOAuthHarness.Tenant;
    private const string Admin = McpOAuthHarness.Admin;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static McpOAuthHarness Create(FakeOAuthServer? fake = null)
        => McpOAuthHarness.Create(fake ?? new FakeOAuthServer(), configureServices: services => services.AddSingleton<McpSessionPool>());

    private static Task<McpServerRecord> SavePerUserAsync(McpOAuthHarness h, string name = "per-user")
        => h.SaveServerAsync(name, connectionMode: McpOAuthConnectionMode.User);

    /// <summary>Connects the user and returns the access token the authorization server issued to them.</summary>
    private static async Task<string> ConnectAsync(McpOAuthHarness h, Guid serverId, string userId)
    {
        await h.ConnectAsync(serverId, userId: userId);
        return h.Fake.LastAccessToken!;
    }

    private static async Task<McpOAuthConnection?> ConnectionOfAsync(McpOAuthHarness h, Guid serverId, string userId)
    {
        var server = await h.ServerAsync(serverId);
        return await h.Store.GetConnectionAsync(Tenant, serverId, McpOAuthTokenService.SubjectFor(server, Tenant, userId)!, Ct);
    }

    private static async Task<string> DiscoverAsync(McpOAuthHarness h, Guid serverId)
    {
        var server = await h.Management.DiscoverMcpToolsAsync(serverId, Tenant, Admin, Ct);
        // A discovered tool starts disabled until an administrator turns it on.
        await h.Services.GetRequiredService<IIntegrationCatalogStore>().UpsertMcpServerAsync(
            server with { Tools = server.Tools.Select(tool => tool with { IsEnabled = true }).ToArray() }, Ct);
        return server.Tools.Single(tool => tool.SourceName == "echo").ExposedName;
    }

    private static ManagedToolInvoker Invoker(McpOAuthHarness h)
        => new(
            h.Services.GetRequiredService<IIntegrationCatalogStore>(),
            OutboundHttpClients.FromUnguarded(new HttpClient()),
            mcpSessionPool: h.Services.GetRequiredService<McpSessionPool>(),
            mcpRemote: h.Services.GetRequiredService<McpRemoteClientFactory>());

    private static ValueTask<ToolInvocationResult> CallAsync(ManagedToolInvoker invoker, string tool, string userId, string tenantId = Tenant)
        => invoker.InvokeAsync(
            new ToolInvocationContext("use-1", tool, """{"text":"hi"}""", AgentRunId.Create(), tenantId) { UserId = userId }, Ct);

    private static string? TokenOfLastCall(McpOAuthHarness h)
        => h.Fake.RequestsTo("/mcp").Last(request => request.RpcMethod == "tools/call").Header("Authorization");

    [Fact]
    public async Task TheDefaultStaysOneConnectionOfTheTenant_UsedByEveryUser()
    {
        await using var h = Create();
        var server = await h.SaveServerAsync("shared");
        var token = await ConnectAsync(h, server.Id, Admin);
        var tool = await DiscoverAsync(h, server.Id);

        await CallAsync(Invoker(h), tool, "somebody-else");

        Assert.Null(server.OAuth!.ConnectionMode);
        Assert.Equal("Bearer " + token, TokenOfLastCall(h));
    }

    [Fact]
    public async Task EachUserCallsWithTheirOwnToken_AlsoThroughThePooledSessions()
    {
        await using var h = Create();
        var server = await SavePerUserAsync(h);
        await ConnectAsync(h, server.Id, Admin);
        var tool = await DiscoverAsync(h, server.Id);
        var alice = await ConnectAsync(h, server.Id, "alice");
        var bob = await ConnectAsync(h, server.Id, "bob");
        var invoker = Invoker(h);

        foreach (var (user, token) in new[] { ("alice", alice), ("bob", bob), ("alice", alice), ("bob", bob) })
        {
            await CallAsync(invoker, tool, user);
            Assert.Equal("Bearer " + token, TokenOfLastCall(h));
        }

        Assert.Equal(2, h.Services.GetRequiredService<McpSessionPool>().Count);
    }

    [Theory]
    [InlineData("mallory")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(Tenant)]
    [InlineData("ADMIN-1")]
    public async Task AUserWithoutAConnectionOfTheirOwn_GetsNothing_AndNothingIsSent(string userId)
    {
        await using var h = Create();
        var server = await SavePerUserAsync(h);
        await ConnectAsync(h, server.Id, Admin);
        var tool = await DiscoverAsync(h, server.Id);
        var invoker = Invoker(h);
        await CallAsync(invoker, tool, Admin);
        var requests = h.Fake.McpRequestCount;

        await Assert.ThrowsAsync<McpOAuthAuthorizationRequiredException>(() => CallAsync(invoker, tool, userId).AsTask());

        Assert.Equal(requests, h.Fake.McpRequestCount);
    }

    [Fact]
    public async Task WithoutAUser_NoClientAndNoDiscoveryGetsAToken()
    {
        await using var h = Create();
        var server = await SavePerUserAsync(h);
        await ConnectAsync(h, server.Id, Admin);
        var saved = await h.ServerAsync(server.Id);

        await Assert.ThrowsAsync<McpOAuthAuthorizationRequiredException>(
            () => h.Tokens.GetAccessTokenAsync(Tenant, saved, Ct).AsTask());
        await Assert.ThrowsAnyAsync<Exception>(() => h.Management.DiscoverMcpToolsAsync(server.Id, Tenant, Ct).AsTask());
        Assert.Equal(0, h.Fake.McpRequestCount - h.Fake.RequestsTo("/mcp").Count(request => request.Header("Authorization") is null));
    }

    [Fact]
    public async Task TheSameUserIdInAnotherTenant_ReachesNoToken_AndNoServer()
    {
        await using var h = Create();
        var server = await SavePerUserAsync(h);
        await ConnectAsync(h, server.Id, "alice");
        var saved = await h.ServerAsync(server.Id);

        await Assert.ThrowsAsync<McpOAuthAuthorizationRequiredException>(
            () => h.Tokens.GetAccessTokenAsync("tenant-b", saved, "alice", Ct).AsTask());
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => h.Flow.GetStatusAsync("tenant-b", server.Id, "alice", Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => h.Flow.AuthorizePersonalAsync("tenant-b", "alice", server.Id, Ct));
        Assert.Empty(await h.Flow.ListPersonalAsync("tenant-b", "alice", Ct));
    }

    [Fact]
    public async Task ThePersonalList_ShowsOnlyTheCallersOwnState()
    {
        await using var h = Create();
        var server = await SavePerUserAsync(h);
        await h.SaveServerAsync("shared");
        await ConnectAsync(h, server.Id, "alice");

        var alice = Assert.Single(await h.Flow.ListPersonalAsync(Tenant, "alice", Ct));
        var bob = Assert.Single(await h.Flow.ListPersonalAsync(Tenant, "bob", Ct));

        Assert.Equal((server.Id, McpOAuthConnectionStatus.Connected), (alice.ServerId, alice.Status));
        Assert.Equal((server.Id, McpOAuthConnectionStatus.NotConnected), (bob.ServerId, bob.Status));
        Assert.Null(bob.ConnectedBy);
    }

    [Fact]
    public async Task APersonalRoute_CannotTouchTheSharedConnectionOfATenantServer()
    {
        await using var h = Create();
        var server = await h.SaveServerAsync("shared");
        await ConnectAsync(h, server.Id, Admin);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => h.Flow.PreviewPersonalAsync(Tenant, server.Id, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => h.Flow.AuthorizePersonalAsync(Tenant, "alice", server.Id, Ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => h.Flow.DisconnectPersonalAsync(Tenant, "alice", server.Id, Ct));
        var (state, code, iss) = await h.AuthorizeAndApproveAsync(server.Id);
        await Assert.ThrowsAsync<McpOAuthException>(
            () => h.Flow.CompletePersonalAsync(Tenant, Admin, new McpOAuthCallbackRequest(code, state, iss, null, null), Ct));
        Assert.Equal(McpOAuthConnectionStatus.Connected, (await h.ConnectionAsync(server.Id))!.Status);
    }

    [Fact]
    public async Task TwoUsersCanSignInAtTheSameTime_AndOneClientIsRegisteredForTheServer()
    {
        await using var h = Create();
        var server = await SavePerUserAsync(h);

        var alice = await h.AuthorizeAndApproveAsync(server.Id, userId: "alice");
        var bob = await h.AuthorizeAndApproveAsync(server.Id, userId: "bob");
        await h.Flow.CompletePersonalAsync(Tenant, "alice", new McpOAuthCallbackRequest(alice.Code, alice.State, alice.Iss, null, null), Ct);
        await h.Flow.CompletePersonalAsync(Tenant, "bob", new McpOAuthCallbackRequest(bob.Code, bob.State, bob.Iss, null, null), Ct);

        Assert.Equal(1, h.Fake.RegistrationCount);
        Assert.Equal(McpOAuthConnectionStatus.Connected, (await ConnectionOfAsync(h, server.Id, "alice"))!.Status);
        Assert.Equal(McpOAuthConnectionStatus.Connected, (await ConnectionOfAsync(h, server.Id, "bob"))!.Status);
    }

    [Fact]
    public async Task ASignInStartedByOneUser_CannotBeCompletedByAnother()
    {
        await using var h = Create();
        var server = await SavePerUserAsync(h);
        var (state, code, iss) = await h.AuthorizeAndApproveAsync(server.Id, userId: "attacker");

        await Assert.ThrowsAsync<McpOAuthException>(
            () => h.Flow.CompletePersonalAsync(Tenant, "victim", new McpOAuthCallbackRequest(code, state, iss, null, null), Ct));

        Assert.Empty(h.Fake.RequestsTo("/token"));
        Assert.NotEqual(McpOAuthConnectionStatus.Connected, (await ConnectionOfAsync(h, server.Id, "victim"))?.Status);
        Assert.NotEqual(McpOAuthConnectionStatus.Connected, (await ConnectionOfAsync(h, server.Id, "attacker"))?.Status);
    }

    [Fact]
    public async Task DisconnectingAndFailing_StayWithTheUserItHappensTo()
    {
        await using var h = Create(new FakeOAuthServer { RegistrationIssuesSecret = true });
        var server = await SavePerUserAsync(h);
        await ConnectAsync(h, server.Id, Admin);
        var tool = await DiscoverAsync(h, server.Id);
        await ConnectAsync(h, server.Id, "alice");
        var bob = await ConnectAsync(h, server.Id, "bob");
        var aliceKey = (await ConnectionOfAsync(h, server.Id, "alice"))!.TokenSecretKey!;
        var invoker = Invoker(h);
        await CallAsync(invoker, tool, "alice");

        await h.Flow.DisconnectPersonalAsync(Tenant, "alice", server.Id, Ct);

        Assert.Null(await h.Secrets.GetAsync(Tenant, aliceKey, Ct));
        await Assert.ThrowsAsync<McpOAuthAuthorizationRequiredException>(() => CallAsync(invoker, tool, "alice").AsTask());
        await CallAsync(invoker, tool, "bob");
        Assert.Equal("Bearer " + bob, TokenOfLastCall(h));
        // The registered client belongs to the server: its secret stays for the other users.
        var connection = (await ConnectionOfAsync(h, server.Id, "bob"))!;
        Assert.NotNull(await h.Secrets.GetAsync(Tenant, connection.ClientSecretKey!, Ct));

        await h.Tokens.RecordInsufficientScopeAsync(Tenant, await h.ServerAsync(server.Id), ["more"], "bob", Ct);

        Assert.Equal(McpOAuthConnectionStatus.NeedsAuthorization, (await ConnectionOfAsync(h, server.Id, "bob"))!.Status);
        Assert.Equal(McpOAuthConnectionStatus.Connected, (await ConnectionOfAsync(h, server.Id, Admin))!.Status);
    }

    [Theory]
    [InlineData(McpOAuthConnectionMode.User, McpOAuthConnectionMode.Tenant)]
    [InlineData(McpOAuthConnectionMode.Tenant, McpOAuthConnectionMode.User)]
    public async Task ChangingTheMode_DeletesEveryTokenOfTheServer(McpOAuthConnectionMode from, McpOAuthConnectionMode to)
    {
        await using var h = Create();
        var server = await h.SaveServerAsync("switch", connectionMode: from);
        await ConnectAsync(h, server.Id, "alice");
        await ConnectAsync(h, server.Id, "bob");
        var before = await h.Store.ListConnectionsAsync(Tenant, Ct);
        var keys = before.Where(connection => connection.TokenSecretKey is not null).Select(connection => connection.TokenSecretKey!).ToArray();

        await h.UpdateModeAsync(server.Id, to);

        Assert.NotEmpty(keys);
        Assert.Empty(await h.Store.ListConnectionsAsync(Tenant, Ct));
        foreach (var key in keys)
        {
            Assert.Null(await h.Secrets.GetAsync(Tenant, key, Ct));
        }
    }

    [Fact]
    public async Task AnUpdateThatDoesNotNameTheMode_KeepsIt_AndTheConnections()
    {
        await using var h = Create();
        var server = await SavePerUserAsync(h);
        await ConnectAsync(h, server.Id, "alice");

        var updated = await h.UpdateModeAsync(server.Id, mode: null);

        Assert.Equal(McpOAuthConnectionMode.User, updated.OAuth!.ConnectionMode);
        Assert.Equal(McpOAuthConnectionStatus.Connected, (await ConnectionOfAsync(h, server.Id, "alice"))!.Status);
    }

    [Theory]
    [InlineData(McpOAuthConnectionMode.User, McpOAuthConnectionMode.Tenant)]
    [InlineData(McpOAuthConnectionMode.Tenant, McpOAuthConnectionMode.User)]
    public async Task ASignInStartedBeforeTheModeChanged_IsRefused(McpOAuthConnectionMode from, McpOAuthConnectionMode to)
    {
        await using var h = Create();
        var server = await h.SaveServerAsync("raced", connectionMode: from);
        var (state, code, iss) = await h.AuthorizeAndApproveAsync(server.Id, userId: "alice");
        // The record changes without the cleanup, as when the callback lands between the two.
        var catalog = h.Services.GetRequiredService<IIntegrationCatalogStore>();
        var current = await h.ServerAsync(server.Id);
        await catalog.UpsertMcpServerAsync(
            current with { OAuth = current.OAuth! with { ConnectionMode = to == McpOAuthConnectionMode.User ? to : null } }, Ct);

        await Assert.ThrowsAsync<McpOAuthException>(
            () => h.Flow.CompleteAsync(Tenant, "alice", new McpOAuthCallbackRequest(code, state, iss, null, null), null, Ct));

        Assert.Empty(h.Fake.RequestsTo("/token"));
    }

    [Fact]
    public async Task DeletingTheServer_DeletesTheTokenOfEveryUser()
    {
        await using var h = Create();
        var server = await SavePerUserAsync(h);
        await ConnectAsync(h, server.Id, "alice");
        await ConnectAsync(h, server.Id, "bob");
        var keys = (await h.Store.ListConnectionsAsync(Tenant, Ct)).Select(connection => connection.TokenSecretKey).OfType<string>().ToArray();

        await h.Flow.CleanupServerAsync(Tenant, Admin, await h.ServerAsync(server.Id), Ct);

        Assert.Equal(2, keys.Length);
        Assert.Empty(await h.Store.ListConnectionsAsync(Tenant, Ct));
        foreach (var key in keys)
        {
            Assert.Null(await h.Secrets.GetAsync(Tenant, key, Ct));
        }
    }

    [Fact]
    public void TheSharedHttpClient_KeepsNoCookies_SoNoCallerSendsAnotherOnesSession()
    {
        using var handler = new McpEndpointPolicy(new McpRemoteOptions()).CreateHandler();

        Assert.False(handler.UseCookies);
    }

    [Fact]
    public async Task ErasingADataSubject_RemovesTheirConnectionsAndTokens_AndOnlyTheirs()
    {
        await using var h = Create();
        var server = await SavePerUserAsync(h);
        var shared = await h.SaveServerAsync("shared");
        await ConnectAsync(h, shared.Id, Admin);
        await ConnectAsync(h, server.Id, "alice");
        await ConnectAsync(h, server.Id, "bob");
        var key = (await ConnectionOfAsync(h, server.Id, "alice"))!.TokenSecretKey!;

        var result = await new DataSubjectEraser(mcpSignIns: h.Flow).EraseAsync(new(Tenant, "alice"), Ct);

        Assert.True(result.Complete);
        Assert.Null(await ConnectionOfAsync(h, server.Id, "alice"));
        Assert.Null(await h.Secrets.GetAsync(Tenant, key, Ct));
        Assert.Equal(McpOAuthConnectionStatus.Connected, (await ConnectionOfAsync(h, server.Id, "bob"))!.Status);
        Assert.Equal(McpOAuthConnectionStatus.Connected, (await h.ConnectionAsync(shared.Id))!.Status);
    }
}
