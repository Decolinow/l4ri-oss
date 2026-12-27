using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Testing.FakeOAuth;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The OAuth sign-in of remote MCP servers through the admin API, against a fake authorization server that is also the protected
/// MCP server (Streamable HTTP and SSE). The routes are off by default (404); with the operator switch on they are administrator
/// only and tenant scoped, the callback works once and only for the administrator who started it, and no response, secret list or
/// audit entry ever carries a token, a code or a state.
/// </summary>
public sealed class CoreApiMcpOAuthJourneyTests
{
    private const string Base = "/api/admin/integrations/mcp-servers";

    private static CoreApiFactory EnabledFactory(FakeOAuthServer fake, bool dynamicRegistration = true)
        => new()
        {
            Settings = new Dictionary<string, string?>
            {
                ["Lari:Runtime:Mcp:AllowedHosts"] = fake.Host,
                ["Lari:Runtime:Mcp:AllowInsecureLoopback"] = "true",
                ["Lari:Runtime:Mcp:OAuth:Enabled"] = "true",
                ["Lari:Runtime:Mcp:OAuth:AllowedAuthorizationServerHosts"] = fake.Host,
                ["Lari:Runtime:Mcp:OAuth:PublicBaseUrl"] = "http://127.0.0.1:5173",
                ["Lari:Runtime:Mcp:OAuth:AllowDynamicRegistration"] = dynamicRegistration ? "true" : "false"
            }
        };

    [Fact]
    public async Task TheRoutesAreOff_AndAnOAuthServerCannotBeSaved_WhileTheOperatorSwitchIsOff()
    {
        await using var fake = new FakeOAuthServer();
        await using var factory = new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                ["Lari:Runtime:Mcp:AllowedHosts"] = fake.Host,
                ["Lari:Runtime:Mcp:AllowInsecureLoopback"] = "true"
            }
        };
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        using var save = await tenant.Client.PostAsJsonAsync(Base, ServerRequest("off", fake.McpUrl, "http"), ct);
        Assert.Equal(HttpStatusCode.BadRequest, save.StatusCode);

        var anyId = Guid.NewGuid();
        foreach (var path in new[] { $"{anyId}/oauth", $"{anyId}/oauth/preview", $"{anyId}/oauth/authorize", $"{anyId}/oauth/disconnect", "oauth/callback" })
        {
            using var response = path.EndsWith("oauth", StringComparison.Ordinal)
                ? await tenant.Client.GetAsync($"{Base}/{path}", ct)
                : await tenant.Client.PostAsJsonAsync($"{Base}/{path}", new { }, ct);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task APerUserServer_LetsAUserWithoutTheIntegrationsPermissionConnectTheirOwnAccount_AndNothingElse()
    {
        await using var fake = new FakeOAuthServer();
        await using var factory = EnabledFactory(fake);
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        await using var otherTenant = await CoreApiTestTenant.CreateAdditionalAsync(factory, admin);
        using var alice = await CreateUserAsync(factory, admin.Client, LariRoles.Viewer);
        using var bob = await CreateUserAsync(factory, admin.Client, LariRoles.Viewer);
        var ct = TestContext.Current.CancellationToken;
        var seen = new StringBuilder();
        const string Mine = "/api/me/mcp-connections";

        using var create = await admin.Client.PostAsJsonAsync(Base, ServerRequest("personal", fake.McpUrl, "http", connectionMode: "user"), ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await ReadAsync(create, seen, ct);
        var serverId = created.GetProperty("id").GetGuid();
        Assert.Equal("user", created.GetProperty("oauth").GetProperty("connectionMode").GetString());
        using var createShared = await admin.Client.PostAsJsonAsync(Base, ServerRequest("shared", fake.McpUrl, "http"), ct);
        var sharedId = (await ReadAsync(createShared, seen, ct)).GetProperty("id").GetGuid();
        using var unknownMode = await admin.Client.PostAsJsonAsync(Base, ServerRequest("typo", fake.McpUrl, "http", connectionMode: "everyone"), ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknownMode.StatusCode);

        // A user sees the per-user server only, and cannot reach the shared one or the admin routes.
        using var list = await alice.GetAsync(Mine, ct);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Equal(serverId, Assert.Single((await ReadAsync(list, seen, ct)).EnumerateArray()).GetProperty("serverId").GetGuid());
        using var shared = await alice.PostAsJsonAsync($"{Mine}/{sharedId}/authorize", new { }, ct);
        Assert.Equal(HttpStatusCode.NotFound, shared.StatusCode);
        using var adminRoute = await alice.PostAsJsonAsync($"{Base}/{serverId}/oauth/authorize", new { }, ct);
        Assert.Equal(HttpStatusCode.Forbidden, adminRoute.StatusCode);
        using var foreign = await otherTenant.Client.PostAsJsonAsync($"{Mine}/{serverId}/authorize", new { }, ct);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

        using var authorize = await alice.PostAsJsonAsync($"{Mine}/{serverId}/authorize", new { }, ct);
        Assert.Equal(HttpStatusCode.OK, authorize.StatusCode);
        var url = (await ReadAsync(authorize, seen, ct)).GetProperty("authorizationUrl").GetString()!;
        var query = FakeOAuthServer.QueryOf(await FakeOAuthServer.ApproveAsync(url));
        using var callback = await alice.PostAsJsonAsync($"{Mine}/callback", new { code = query["code"], state = query["state"] }, ct);
        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
        Assert.Equal("connected", (await ReadAsync(callback, seen, ct)).GetProperty("status").GetString(), ignoreCase: true);

        // Bob and the administrator still have no connection, and Bob cannot remove Alice's.
        using var bobList = await bob.GetAsync(Mine, ct);
        Assert.Equal("notConnected", (await ReadAsync(bobList, seen, ct))[0].GetProperty("status").GetString(), ignoreCase: true);
        using var adminStatus = await admin.Client.GetAsync($"{Base}/{serverId}/oauth", ct);
        Assert.Equal("notConnected", (await ReadAsync(adminStatus, seen, ct)).GetProperty("status").GetString(), ignoreCase: true);
        using var discover = await admin.Client.PostAsync($"{Base}/{serverId}/discover", null, ct);
        Assert.Equal(HttpStatusCode.BadRequest, discover.StatusCode);
        using var bobDisconnect = await bob.PostAsync($"{Mine}/{serverId}/disconnect", null, ct);
        Assert.Equal(HttpStatusCode.OK, bobDisconnect.StatusCode);
        using var aliceList = await alice.GetAsync(Mine, ct);
        Assert.Equal("connected", (await ReadAsync(aliceList, seen, ct))[0].GetProperty("status").GetString(), ignoreCase: true);
        Assert.DoesNotContain(fake.LastAccessToken!, seen.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamableHttp_FullJourney_ConnectCallDisconnect_WithoutAnySecretInAResponseTheSecretListOrTheAudit()
    {
        await using var fake = new FakeOAuthServer();
        await using var factory = EnabledFactory(fake);
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        await using var otherTenant = await CoreApiTestTenant.CreateAdditionalAsync(factory, admin);
        using var otherAdmin = await CreateUserAsync(factory, admin.Client, LariRoles.Administrator);
        using var viewer = await CreateUserAsync(factory, admin.Client, LariRoles.Viewer);
        var ct = TestContext.Current.CancellationToken;
        var seen = new StringBuilder();

        // Create: the definition carries the OAuth settings and the status, never a token.
        using var create = await admin.Client.PostAsJsonAsync(Base, ServerRequest("oauth-http", fake.McpUrl, "http", scopes: "mcp:tools"), ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await ReadAsync(create, seen, ct);
        var serverId = created.GetProperty("id").GetGuid();
        Assert.Equal("auto", created.GetProperty("oauth").GetProperty("registration").GetString());
        Assert.Equal("notConnected", created.GetProperty("oauthStatus").GetProperty("status").GetString(), ignoreCase: true);

        // Roles and tenants.
        using var viewerStatus = await viewer.GetAsync($"{Base}/{serverId}/oauth", ct);
        Assert.Equal(HttpStatusCode.Forbidden, viewerStatus.StatusCode);
        using var foreign = await otherTenant.Client.GetAsync($"{Base}/{serverId}/oauth", ct);
        using var foreignAuthorize = await otherTenant.Client.PostAsJsonAsync($"{Base}/{serverId}/oauth/authorize", new { }, ct);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreignAuthorize.StatusCode);

        // Preview: discovery only, nothing registered yet.
        using var preview = await admin.Client.PostAsJsonAsync($"{Base}/{serverId}/oauth/preview", new { }, ct);
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var previewJson = await ReadAsync(preview, seen, ct);
        Assert.Equal("dynamic", previewJson.GetProperty("registration").GetString());
        Assert.Equal("http://127.0.0.1:5173/oauth/mcp/callback", previewJson.GetProperty("redirectUri").GetString());
        Assert.Equal(0, fake.RegistrationCount);

        // Authorize, then the browser round trip.
        using var authorize = await admin.Client.PostAsJsonAsync($"{Base}/{serverId}/oauth/authorize", new { }, ct);
        Assert.Equal(HttpStatusCode.OK, authorize.StatusCode);
        var authorizeJson = await ReadAsync(authorize, seen, ct);
        Assert.Equal(1, fake.RegistrationCount);
        var redirect = await FakeOAuthServer.ApproveAsync(authorizeJson.GetProperty("authorizationUrl").GetString()!);
        var query = FakeOAuthServer.QueryOf(redirect);

        // Another administrator, a viewer and another tenant cannot finish the attempt that was not theirs.
        using var wrongUser = await otherAdmin.PostAsJsonAsync($"{Base}/oauth/callback", new { code = query["code"], state = query["state"] }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, wrongUser.StatusCode);
        using var viewerCallback = await viewer.PostAsJsonAsync($"{Base}/oauth/callback", new { code = query["code"], state = query["state"] }, ct);
        Assert.Equal(HttpStatusCode.Forbidden, viewerCallback.StatusCode);
        Assert.Equal(0, fake.TokenRequestCount("authorization_code"));

        // The wrong user consumed the attempt: the right one must start again.
        using var authorizeAgain = await admin.Client.PostAsJsonAsync($"{Base}/{serverId}/oauth/authorize", new { }, ct);
        var again = await ReadAsync(authorizeAgain, seen, ct);
        redirect = await FakeOAuthServer.ApproveAsync(again.GetProperty("authorizationUrl").GetString()!);
        query = FakeOAuthServer.QueryOf(redirect);

        using var callback = await admin.Client.PostAsJsonAsync($"{Base}/oauth/callback", new { code = query["code"], state = query["state"] }, ct);
        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
        var connected = await ReadAsync(callback, seen, ct);
        Assert.Equal("connected", connected.GetProperty("status").GetString(), ignoreCase: true);
        Assert.Equal(1, fake.TokenRequestCount("authorization_code"));

        // The same callback twice is refused.
        using var replay = await admin.Client.PostAsJsonAsync($"{Base}/oauth/callback", new { code = query["code"], state = query["state"] }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.Equal(1, fake.TokenRequestCount("authorization_code"));

        // The connection is usable: tool discovery goes through the bearer token.
        using var discover = await admin.Client.PostAsync($"{Base}/{serverId}/discover", null, ct);
        Assert.Equal(HttpStatusCode.OK, discover.StatusCode);
        var discovered = await ReadAsync(discover, seen, ct);
        Assert.Contains(discovered.GetProperty("tools").EnumerateArray(), tool => tool.GetProperty("sourceName").GetString() == "echo");
        Assert.Contains(fake.Requests, request => request.Path == fake.McpPath && request.Header("Authorization") == "Bearer " + fake.LastAccessToken);

        // The list shows the status; the secret list hides the reserved keys; the other tenant sees nothing.
        using var list = await admin.Client.GetAsync(Base, ct);
        var listJson = await ReadAsync(list, seen, ct);
        Assert.Equal("connected", listJson[0].GetProperty("oauthStatus").GetProperty("status").GetString(), ignoreCase: true);
        using var secrets = await admin.Client.GetAsync("/api/admin/secrets", ct);
        var secretsText = await secrets.Content.ReadAsStringAsync(ct);
        seen.Append(secretsText);
        Assert.DoesNotContain("mcp-oauth", secretsText, StringComparison.OrdinalIgnoreCase);
        using var otherList = await otherTenant.Client.GetAsync(Base, ct);
        Assert.Equal("[]", (await otherList.Content.ReadAsStringAsync(ct)).Trim());

        // The reserved keys cannot be written through the secrets API.
        using var writeReserved = await admin.Client.PostAsJsonAsync("/api/admin/secrets", new { key = $"mcp-oauth/{serverId:N}/default", value = "x" }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, writeReserved.StatusCode);

        // A definition cannot mix OAuth with another credential.
        using var mixed = await admin.Client.PutAsJsonAsync(
            $"{Base}/{serverId}",
            new
            {
                name = "oauth-http", command = "", isEnabled = true, transport = "http", url = fake.McpUrl,
                authentication = new { type = "Bearer", secretKey = "anything" },
                oauth = new { scopes = "mcp:tools" }
            },
            ct);
        Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);

        // Disconnect: best effort revoke, then the connection is gone.
        using var disconnect = await admin.Client.PostAsync($"{Base}/{serverId}/oauth/disconnect", null, ct);
        Assert.Equal(HttpStatusCode.OK, disconnect.StatusCode);
        var disconnected = await ReadAsync(disconnect, seen, ct);
        Assert.Equal("notConnected", disconnected.GetProperty("status").GetString(), ignoreCase: true);
        Assert.True(fake.RevokeCount >= 1);
        using var afterDisconnect = await admin.Client.PostAsync($"{Base}/{serverId}/discover", null, ct);
        Assert.NotEqual(HttpStatusCode.OK, afterDisconnect.StatusCode);

        // Nothing secret travelled to the console and nothing secret was audited.
        var text = seen.ToString();
        // (The state is in the authorization address by design: the browser needs it. The tokens and the code never are.)
        foreach (var secret in new[] { fake.LastAccessToken, fake.LastRefreshToken, query["code"] })
        {
            Assert.False(string.IsNullOrEmpty(secret));
            Assert.DoesNotContain(secret!, text, StringComparison.Ordinal);
        }

        var audit = await factory.Services.GetRequiredService<ISecurityAuditStore>().ListAsync(admin.TenantId, null, 500, ct);
        var actions = audit.Select(entry => entry.Action).ToHashSet();
        Assert.Contains(SecurityAuditAction.McpOAuthAuthorizationStarted, actions);
        Assert.Contains(SecurityAuditAction.McpOAuthClientRegistered, actions);
        Assert.Contains(SecurityAuditAction.McpOAuthConnected, actions);
        Assert.Contains(SecurityAuditAction.McpOAuthAuthorizationFailed, actions);
        Assert.Contains(SecurityAuditAction.McpOAuthDisconnected, actions);
        foreach (var entry in audit.Where(entry => entry.Action.ToString().StartsWith("McpOAuth", StringComparison.Ordinal)))
        {
            foreach (var secret in new[] { fake.LastAccessToken!, fake.LastRefreshToken!, query["code"], query["state"] })
            {
                Assert.DoesNotContain(secret, entry.Detail, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task ADeniedAuthorization_IsAFailure_AndTheServerStaysNotConnected()
    {
        await using var fake = new FakeOAuthServer();
        await using var factory = EnabledFactory(fake);
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        using var create = await admin.Client.PostAsJsonAsync(Base, ServerRequest("oauth-denied", fake.McpUrl, "http"), ct);
        var serverId = (await ReadAsync(create, new StringBuilder(), ct)).GetProperty("id").GetGuid();

        fake.NextAuthorizationError = "access_denied";
        using var authorize = await admin.Client.PostAsJsonAsync($"{Base}/{serverId}/oauth/authorize", new { }, ct);
        var url = (await ReadAsync(authorize, new StringBuilder(), ct)).GetProperty("authorizationUrl").GetString()!;
        var query = FakeOAuthServer.QueryOf(await FakeOAuthServer.ApproveAsync(url));
        Assert.Equal("access_denied", query["error"]);

        using var callback = await admin.Client.PostAsJsonAsync($"{Base}/oauth/callback", new { error = query["error"], state = query["state"] }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);
        Assert.Equal(0, fake.TokenRequestCount("authorization_code"));

        using var status = await admin.Client.GetAsync($"{Base}/{serverId}/oauth", ct);
        var json = await ReadAsync(status, new StringBuilder(), ct);
        Assert.NotEqual("connected", json.GetProperty("status").GetString(), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AServerWithoutDynamicRegistration_NeedsAClientId_AndAPreRegisteredClientConnects()
    {
        await using var fake = new FakeOAuthServer();
        await using var factory = EnabledFactory(fake, dynamicRegistration: false);
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        using var create = await admin.Client.PostAsJsonAsync(Base, ServerRequest("oauth-manual", fake.McpUrl, "http"), ct);
        var serverId = (await ReadAsync(create, new StringBuilder(), ct)).GetProperty("id").GetGuid();
        using var refused = await admin.Client.PostAsJsonAsync($"{Base}/{serverId}/oauth/authorize", new { }, ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(0, fake.RegistrationCount);

        using var update = await admin.Client.PutAsJsonAsync(
            $"{Base}/{serverId}",
            ServerRequest("oauth-manual", fake.McpUrl, "http", clientId: fake.PreRegisteredClientId),
            ct);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal("preRegistered", (await ReadAsync(update, new StringBuilder(), ct)).GetProperty("oauth").GetProperty("registration").GetString());

        using var authorize = await admin.Client.PostAsJsonAsync($"{Base}/{serverId}/oauth/authorize", new { }, ct);
        Assert.Equal(HttpStatusCode.OK, authorize.StatusCode);
        var url = (await ReadAsync(authorize, new StringBuilder(), ct)).GetProperty("authorizationUrl").GetString()!;
        var query = FakeOAuthServer.QueryOf(await FakeOAuthServer.ApproveAsync(url));
        using var callback = await admin.Client.PostAsJsonAsync($"{Base}/oauth/callback", new { code = query["code"], state = query["state"] }, ct);
        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
        Assert.Equal(0, fake.RegistrationCount);
    }

    [Fact]
    public async Task LegacySse_ConnectsAndDiscoversTools_WithTheBearerToken()
    {
        await using var fake = new FakeOAuthServer();
        await using var factory = EnabledFactory(fake);
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        using var create = await admin.Client.PostAsJsonAsync(Base, ServerRequest("oauth-sse", fake.SseUrl, "sse"), ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var serverId = (await ReadAsync(create, new StringBuilder(), ct)).GetProperty("id").GetGuid();

        using var authorize = await admin.Client.PostAsJsonAsync($"{Base}/{serverId}/oauth/authorize", new { }, ct);
        Assert.Equal(HttpStatusCode.OK, authorize.StatusCode);
        var url = (await ReadAsync(authorize, new StringBuilder(), ct)).GetProperty("authorizationUrl").GetString()!;
        var query = FakeOAuthServer.QueryOf(await FakeOAuthServer.ApproveAsync(url));
        using var callback = await admin.Client.PostAsJsonAsync($"{Base}/{serverId}/oauth/callback", new { code = query["code"], state = query["state"] }, ct);
        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);

        using var discover = await admin.Client.PostAsync($"{Base}/{serverId}/discover", null, ct);
        Assert.Equal(HttpStatusCode.OK, discover.StatusCode);
        var discovered = await ReadAsync(discover, new StringBuilder(), ct);
        Assert.Contains(discovered.GetProperty("tools").EnumerateArray(), tool => tool.GetProperty("sourceName").GetString() == "echo");
        // The unauthenticated discovery probe has no header; every other request carries the token.
        var authorized = fake.Requests.Where(request => request.Path is "/sse" or "/messages" && request.Header("Authorization") is not null).ToArray();
        Assert.Contains(authorized, request => request.Path == "/sse");
        Assert.Contains(authorized, request => request.Path == "/messages");
        Assert.All(authorized, request => Assert.Equal("Bearer " + fake.LastAccessToken, request.Header("Authorization")));
    }

    [Fact]
    public async Task DeletingTheServer_RevokesAndRemovesTheConnection()
    {
        await using var fake = new FakeOAuthServer();
        await using var factory = EnabledFactory(fake);
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var ct = TestContext.Current.CancellationToken;

        using var create = await admin.Client.PostAsJsonAsync(Base, ServerRequest("oauth-delete", fake.McpUrl, "http"), ct);
        var serverId = (await ReadAsync(create, new StringBuilder(), ct)).GetProperty("id").GetGuid();
        using var authorize = await admin.Client.PostAsJsonAsync($"{Base}/{serverId}/oauth/authorize", new { }, ct);
        var url = (await ReadAsync(authorize, new StringBuilder(), ct)).GetProperty("authorizationUrl").GetString()!;
        var query = FakeOAuthServer.QueryOf(await FakeOAuthServer.ApproveAsync(url));
        using var callback = await admin.Client.PostAsJsonAsync($"{Base}/oauth/callback", new { code = query["code"], state = query["state"] }, ct);
        Assert.Equal(HttpStatusCode.OK, callback.StatusCode);

        using var delete = await admin.Client.DeleteAsync($"{Base}/{serverId}", ct);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.True(fake.RevokeCount >= 1);
        using var status = await admin.Client.GetAsync($"{Base}/{serverId}/oauth", ct);
        Assert.Equal(HttpStatusCode.NotFound, status.StatusCode);
    }

    private static object ServerRequest(string name, string url, string transport, string? scopes = null, string? clientId = null, string? connectionMode = null)
        => new
        {
            name,
            command = "",
            isEnabled = true,
            transport,
            url,
            oauth = new { clientId, scopes, connectionMode }
        };

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, StringBuilder seen, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        seen.Append(text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<HttpClient> CreateUserAsync(CoreApiFactory factory, HttpClient administrator, string role)
    {
        var userName = $"oauth-{role}-{Guid.NewGuid():N}"[..32].ToLowerInvariant();
        using var create = await administrator.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName,
                email = $"{userName}@example.test",
                displayName = userName,
                password = "Valid-password-42!",
                profileIds = new[] { role.ToLowerInvariant() }
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var client = factory.CreateClient();
        try
        {
            using var login = await client.PostAsJsonAsync(
                "/api/auth/login",
                new { tenantId = "default", identifier = userName, password = "Valid-password-42!" },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            using var result = JsonDocument.Parse(await login.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", result.RootElement.GetProperty("accessToken").GetString());
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
