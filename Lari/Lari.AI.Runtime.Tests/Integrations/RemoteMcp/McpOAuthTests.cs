using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Integrations.OAuth;
using Lari.AI.Core.Secrets.Domain;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Runtime.Integrations;
using Lari.AI.Runtime.Integrations.Mcp.OAuth;
using Lari.AI.Runtime.Secrets.Infrastructure;
using Lari.AI.Testing.FakeOAuth;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Integrations.RemoteMcp;

/// <summary>Pure pieces of the OAuth sign-in: the challenge header, the canonical resource, the scope list, the reserved keys.</summary>
public sealed class McpOAuthPrimitivesTests
{
    [Fact]
    public void ABearerChallenge_ExposesItsParameters()
    {
        var challenge = McpOAuthChallenge.FirstBearer([
            "Bearer realm=\"mcp\", resource_metadata=\"https://example.test/.well-known/oauth-protected-resource\", scope=\"files:read files:write\""]);

        Assert.NotNull(challenge);
        Assert.Equal("https://example.test/.well-known/oauth-protected-resource", challenge!.ResourceMetadata);
        Assert.Equal("files:read files:write", challenge.Scope);
        Assert.Null(challenge.Error);
    }

    [Fact]
    public void AChallengeList_PicksTheBearerAndReadsTheErrorOfAScopeRefusal()
    {
        var challenge = McpOAuthChallenge.FirstBearer([
            "Basic realm=\"x\"", "Bearer error=\"insufficient_scope\", scope=\"admin\", error_description=\"more scope\""]);

        Assert.Equal("insufficient_scope", challenge!.Error);
        Assert.Equal("admin", challenge.Scope);
    }

    [Fact]
    public void AnOversizedOrMissingHeader_IsNotAChallenge()
    {
        Assert.Null(McpOAuthChallenge.FirstBearer(null));
        Assert.Null(McpOAuthChallenge.FirstBearer(["Bearer scope=\"" + new string('a', McpOAuthChallenge.MaxHeaderLength) + "\""]));
        Assert.Null(McpOAuthChallenge.FirstBearer(["Basic realm=\"x\""]));
    }

    [Theory]
    [InlineData("https://Example.TEST:443/mcp/", "https://example.test/mcp")]
    [InlineData("https://example.test:8443/a/b?x=1#frag", "https://example.test:8443/a/b")]
    [InlineData("http://127.0.0.1:5000", "http://127.0.0.1:5000")]
    public void TheCanonicalResource_IsLowerCaseWithoutQueryFragmentOrTrailingSlash(string input, string expected)
        => Assert.Equal(expected, McpOAuthUris.Canonical(new Uri(input)));

    [Fact]
    public void Scopes_SplitOnSpacesAndCommas_WithoutDuplicates()
        => Assert.Equal(["a", "b", "c"], McpOAuthUris.SplitScopes("a  b,c a"));

    [Theory]
    [InlineData("mcp-oauth/abc/tenant", true)]
    [InlineData("MCP-OAUTH-CLIENT/abc", true)]
    [InlineData("  mcp-oauth/x", true)]
    [InlineData("my-api-token", false)]
    [InlineData("", false)]
    public void TheReservedSecretPrefixes_AreRecognised(string key, bool reserved)
        => Assert.Equal(reserved, McpOAuthSecretKeys.IsReserved(key));

    [Fact]
    public void TheCallbackAddress_NeedsAnHttpsOrLoopbackPublicBaseUrl()
    {
        Assert.Equal("https://console.example.test/oauth/mcp/callback", new McpOAuthOptions { PublicBaseUrl = "https://console.example.test/" }.CallbackUri!.AbsoluteUri);
        Assert.Equal("http://127.0.0.1:5173/oauth/mcp/callback", new McpOAuthOptions { PublicBaseUrl = "http://127.0.0.1:5173" }.CallbackUri!.AbsoluteUri);
        Assert.Null(new McpOAuthOptions { PublicBaseUrl = "http://console.example.test" }.CallbackUri);
        Assert.Null(new McpOAuthOptions { PublicBaseUrl = "https://user:pw@console.example.test" }.CallbackUri);
        Assert.Null(new McpOAuthOptions().CallbackUri);
    }
}

/// <summary>Discovery, registration and the authorization flow against the fake authorization server.</summary>
public sealed class McpOAuthFlowTests
{
    [Fact]
    public async Task TheFullFlow_ConnectsAndSendsTheTokenOnlyToTheMcpServer_WithPkceAndTheResource()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("full", scopes: "mcp:tools");

        var started = await h.Flow.AuthorizeAsync(McpOAuthHarness.Tenant, McpOAuthHarness.Admin, server.Id, null, TestContext.Current.CancellationToken);
        var url = new Uri(started.AuthorizationUrl);
        var query = FakeOAuthServer.QueryOf(url);
        Assert.Equal(h.Fake.Origin, url.GetLeftPart(UriPartial.Authority));
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal(43, query["code_challenge"].Length);
        Assert.Equal(h.Fake.McpUrl, query["resource"]);
        Assert.Equal("http://127.0.0.1:5173/oauth/mcp/callback", query["redirect_uri"]);
        Assert.Equal("mcp:tools", query["scope"]);
        Assert.True(query["state"].Length >= 32);
        Assert.DoesNotContain("verifier", started.AuthorizationUrl, StringComparison.OrdinalIgnoreCase);

        var redirect = FakeOAuthServer.QueryOf(await FakeOAuthServer.ApproveAsync(started.AuthorizationUrl));
        var status = await h.Flow.CompleteAsync(
            McpOAuthHarness.Tenant, McpOAuthHarness.Admin, new McpOAuthCallbackRequest(redirect["code"], redirect["state"], null, null, null), null, TestContext.Current.CancellationToken);

        Assert.Equal(McpOAuthConnectionStatus.Connected, status.Status);
        Assert.Equal(h.Fake.Host, status.IssuerHost);
        Assert.Equal(["mcp:tools"], status.Scopes);
        Assert.True(status.HasRefreshToken);
        Assert.Equal("dynamic", status.Registration);
        var exchange = Assert.Single(h.Fake.RequestsTo("/token"));
        Assert.Equal(h.Fake.McpUrl, exchange.Form["resource"]);

        var tools = (await h.Management.DiscoverMcpToolsAsync(server.Id, McpOAuthHarness.Tenant, TestContext.Current.CancellationToken)).Tools;
        Assert.Contains(tools, tool => tool.SourceName == "echo");
        Assert.All(
            h.Fake.RequestsTo("/mcp").Where(request => request.Header("Authorization") is not null),
            request => Assert.Equal("Bearer " + h.Fake.LastAccessToken, request.Header("Authorization")));
        Assert.DoesNotContain(h.Fake.Requests, request => request.Path != "/mcp" && request.Header("Authorization")?.StartsWith("Bearer", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task TheTokensAreOneSealedTenantSecretUnderTheReservedPrefix_AndTheConnectionRowHoldsNone()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("sealed");
        await h.ConnectAsync(server.Id);

        var key = McpOAuthSecretKeys.Token(server.Id, McpOAuthTokenService.SubjectFor(McpOAuthHarness.Tenant));
        var stored = await h.Secrets.GetAsync(McpOAuthHarness.Tenant, key, TestContext.Current.CancellationToken);
        Assert.NotNull(stored);
        Assert.DoesNotContain(h.Fake.LastAccessToken!, stored!.EncryptedValue, StringComparison.Ordinal);
        Assert.DoesNotContain(h.Fake.LastRefreshToken!, stored.EncryptedValue, StringComparison.Ordinal);

        var connection = await h.ConnectionAsync(server.Id);
        Assert.Equal(key, connection!.TokenSecretKey);
        Assert.DoesNotContain(h.Fake.LastAccessToken!, System.Text.Json.JsonSerializer.Serialize(connection), StringComparison.Ordinal);
        Assert.DoesNotContain(h.Fake.LastRefreshToken!, System.Text.Json.JsonSerializer.Serialize(connection), StringComparison.Ordinal);
    }

    [Fact]
    public async Task APreRegisteredClient_IsUsedWithoutRegistering()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("pre", clientId: h.Fake.PreRegisteredClientId);

        var status = await h.ConnectAsync(server.Id);

        Assert.Equal("preRegistered", status.Registration);
        Assert.Equal(0, h.Fake.RegistrationCount);
    }

    [Fact]
    public async Task WithoutDynamicRegistrationAllowedOrOffered_TheConnectStepAsksForAClientId()
    {
        await using (var h = McpOAuthHarness.Create(new FakeOAuthServer(), s => s["Lari:Runtime:Mcp:OAuth:AllowDynamicRegistration"] = "false"))
        {
            var server = await h.SaveServerAsync("no-dcr-operator");
            var error = await Assert.ThrowsAsync<McpOAuthException>(() => h.Flow.AuthorizeAsync(
                McpOAuthHarness.Tenant, McpOAuthHarness.Admin, server.Id, null, TestContext.Current.CancellationToken));
            Assert.Contains("client", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, h.Fake.RegistrationCount);
        }

        await using (var h = McpOAuthHarness.Create(new FakeOAuthServer { AdvertiseRegistration = false }))
        {
            var server = await h.SaveServerAsync("no-dcr-server");
            await Assert.ThrowsAsync<McpOAuthException>(() => h.Flow.AuthorizeAsync(
                McpOAuthHarness.Tenant, McpOAuthHarness.Admin, server.Id, null, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task ADynamicClientIsRegisteredOnce_AndItsSecretLivesUnderTheReservedClientPrefix()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { RegistrationIssuesSecret = true });
        var server = await h.SaveServerAsync("secret-client");

        await h.ConnectAsync(server.Id);
        await h.ConnectAsync(server.Id);

        Assert.Equal(1, h.Fake.RegistrationCount);
        var stored = await h.Secrets.GetAsync(McpOAuthHarness.Tenant, McpOAuthSecretKeys.Client(server.Id), TestContext.Current.CancellationToken);
        Assert.NotNull(stored);
        Assert.Contains(h.Fake.RequestsTo("/token"), request => request.Form.ContainsKey("client_secret"));
    }

    [Fact]
    public async Task TheRegistration_DoesNotSendTheTenantToTheAuthorizationServer()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("anonymous-client");

        await h.ConnectAsync(server.Id);

        Assert.Equal("Lari.AI", h.Fake.LastRegistration!["client_name"]!.ToString());
    }

    [Fact]
    public async Task TheProtectedResourceMetadata_IsFoundAtTheWellKnownAddresses_WhenTheChallengeHasNoPointer()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { PrmInChallenge = false, PrmAtRoot = false });
        var server = await h.SaveServerAsync("well-known");

        var status = await h.ConnectAsync(server.Id);

        Assert.Equal(McpOAuthConnectionStatus.Connected, status.Status);
        Assert.Contains(h.Fake.Requests, request => request.Path == "/.well-known/oauth-protected-resource/mcp");
    }

    [Fact]
    public async Task TheAuthorizationServerMetadata_FallsBackToOpenIdConfiguration()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { AsMetadataAtOAuthPath = false });
        var server = await h.SaveServerAsync("openid");

        Assert.Equal(McpOAuthConnectionStatus.Connected, (await h.ConnectAsync(server.Id)).Status);
        Assert.Contains(h.Fake.Requests, request => request.Path == "/.well-known/openid-configuration");
    }

    public static TheoryData<string> RefusedServers() => new()
    {
        "resource-mismatch", "issuer-mismatch", "no-pkce", "private-token-endpoint", "unlisted-authorization-server"
    };

    [Theory]
    [MemberData(nameof(RefusedServers))]
    public async Task ADiscoveryThatCannotBeTrusted_IsRefused_BeforeTheBrowserIsSent(string defect)
    {
        var fake = new FakeOAuthServer();
        switch (defect)
        {
            case "resource-mismatch": fake.PrmResourceOverride = "https://other.example.test/mcp"; break;
            case "issuer-mismatch": fake.IssuerOverride = "https://other.example.test"; fake.PrmAuthorizationServers = [fake.Origin]; break;
            case "no-pkce": fake.AdvertisePkceS256 = false; break;
            case "private-token-endpoint": fake.TokenEndpointOverride = "http://10.0.0.5/token"; break;
            case "unlisted-authorization-server": fake.PrmAuthorizationServers = ["https://auth.example.test"]; break;
        }

        await using var h = McpOAuthHarness.Create(fake);
        var server = await h.SaveServerAsync("refused-" + defect);

        await Assert.ThrowsAsync<McpOAuthException>(() => h.Flow.AuthorizeAsync(
            McpOAuthHarness.Tenant, McpOAuthHarness.Admin, server.Id, null, TestContext.Current.CancellationToken));
        Assert.Equal(0, fake.RegistrationCount);
        Assert.Empty(fake.RequestsTo("/authorize"));
    }

    [Fact]
    public async Task AnEmptyHostAllowList_RefusesEveryFlow()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer(), s => s["Lari:Runtime:Mcp:OAuth:AllowedAuthorizationServerHosts"] = string.Empty);
        var server = await h.SaveServerAsync("empty-list");

        await Assert.ThrowsAsync<McpOAuthException>(() => h.Flow.AuthorizeAsync(
            McpOAuthHarness.Tenant, McpOAuthHarness.Admin, server.Id, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TheSwitchOff_NothingWorks_AndNoRequestIsMade()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer(), s => s["Lari:Runtime:Mcp:OAuth:Enabled"] = "false");

        Assert.False(h.Flow.Enabled);
        await Assert.ThrowsAsync<McpOAuthDisabledException>(() => h.Flow.GetStatusAsync(McpOAuthHarness.Tenant, Guid.NewGuid(), TestContext.Current.CancellationToken));
        Assert.Empty(h.Fake.Requests);
    }

    [Fact]
    public async Task TheAttempt_IsSingleUse_AndBoundToItsState()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("single-use");
        var (state, code, _) = await h.AuthorizeAndApproveAsync(server.Id);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<McpOAuthException>(() => h.Flow.CompleteAsync(
            McpOAuthHarness.Tenant, McpOAuthHarness.Admin, new McpOAuthCallbackRequest(code, "not-the-state", null, null, null), null, ct));
        await h.Flow.CompleteAsync(McpOAuthHarness.Tenant, McpOAuthHarness.Admin, new McpOAuthCallbackRequest(code, state, null, null, null), null, ct);
        await Assert.ThrowsAsync<McpOAuthException>(() => h.Flow.CompleteAsync(
            McpOAuthHarness.Tenant, McpOAuthHarness.Admin, new McpOAuthCallbackRequest(code, state, null, null, null), null, ct));
        Assert.Equal(1, h.Fake.TokenRequestCount("authorization_code"));
    }

    [Fact]
    public async Task ACallbackOnTheRouteOfAServerThatDoesNotExist_IsNotFound_AndTakesNoAttempt()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("owner");
        var ct = TestContext.Current.CancellationToken;
        var (state, code, _) = await h.AuthorizeAndApproveAsync(server.Id);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => h.Flow.CompleteAsync(
            McpOAuthHarness.Tenant, McpOAuthHarness.Admin, new McpOAuthCallbackRequest(code, state, null, null, null), Guid.NewGuid(), ct));

        // The attempt was not consumed by the refused call: the right route still completes it.
        var status = await h.Flow.CompleteAsync(
            McpOAuthHarness.Tenant, McpOAuthHarness.Admin, new McpOAuthCallbackRequest(code, state, null, null, null), server.Id, ct);
        Assert.NotNull(status);
    }

    [Fact]
    public async Task ACallbackOfAnotherUserOrTenantOrServer_IsRefused_AndConsumesTheAttempt()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("owner");
        var other = await h.SaveServerAsync("other", url: h.Fake.McpUrl + "/");
        var ct = TestContext.Current.CancellationToken;

        var (state, code, _) = await h.AuthorizeAndApproveAsync(server.Id);
        await Assert.ThrowsAsync<McpOAuthException>(() => h.Flow.CompleteAsync(
            McpOAuthHarness.Tenant, "someone-else", new McpOAuthCallbackRequest(code, state, null, null, null), null, ct));
        await Assert.ThrowsAsync<McpOAuthException>(() => h.Flow.CompleteAsync(
            McpOAuthHarness.Tenant, McpOAuthHarness.Admin, new McpOAuthCallbackRequest(code, state, null, null, null), null, ct));

        (state, code, _) = await h.AuthorizeAndApproveAsync(server.Id);
        await Assert.ThrowsAsync<McpOAuthException>(() => h.Flow.CompleteAsync(
            "tenant-b", McpOAuthHarness.Admin, new McpOAuthCallbackRequest(code, state, null, null, null), null, ct));
        await Assert.ThrowsAsync<McpOAuthException>(() => h.Flow.CompleteAsync(
            McpOAuthHarness.Tenant, McpOAuthHarness.Admin, new McpOAuthCallbackRequest(code, state, null, null, null), other.Id, ct));
        Assert.Equal(0, h.Fake.TokenRequestCount("authorization_code"));
        Assert.Contains((await h.Audit.ListAsync(McpOAuthHarness.Tenant, null, 100, ct)), e => e.Action == SecurityAuditAction.McpOAuthAuthorizationFailed);
    }

    [Fact]
    public async Task AnErrorResponse_FailsTheConnect_WithoutExchangingAnything()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { NextAuthorizationError = "access_denied" });
        var server = await h.SaveServerAsync("denied");
        var (state, _, _) = await h.AuthorizeAndApproveAsync(server.Id);

        var error = await Assert.ThrowsAsync<McpOAuthException>(() => h.Flow.CompleteAsync(
            McpOAuthHarness.Tenant, McpOAuthHarness.Admin, new McpOAuthCallbackRequest(null, state, null, "access_denied", "nope"), null, TestContext.Current.CancellationToken));

        Assert.Contains("access_denied", error.Message, StringComparison.Ordinal);
        Assert.Equal(0, h.Fake.TokenRequestCount("authorization_code"));
        Assert.NotEqual(McpOAuthConnectionStatus.Connected, (await h.Flow.GetStatusAsync(McpOAuthHarness.Tenant, server.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task TheIssuerParameter_IsCheckedWhenPresentOrRequired()
    {
        await using (var h = McpOAuthHarness.Create(new FakeOAuthServer { IssInRedirect = "https://evil.example.test" }))
        {
            var server = await h.SaveServerAsync("iss-mismatch");
            await Assert.ThrowsAsync<McpOAuthException>(() => h.ConnectAsync(server.Id));
            Assert.Equal(0, h.Fake.TokenRequestCount("authorization_code"));
        }

        await using (var h = McpOAuthHarness.Create(new FakeOAuthServer { AdvertiseIssParameter = true }))
        {
            var server = await h.SaveServerAsync("iss-required");
            await Assert.ThrowsAsync<McpOAuthException>(() => h.ConnectAsync(server.Id));
        }

        var fake = new FakeOAuthServer { AdvertiseIssParameter = true };
        fake.IssInRedirect = fake.Origin;
        await using (var h = McpOAuthHarness.Create(fake))
        {
            var server = await h.SaveServerAsync("iss-ok");
            Assert.Equal(McpOAuthConnectionStatus.Connected, (await h.ConnectAsync(server.Id)).Status);
        }
    }

    [Fact]
    public async Task ATokenResponseWithoutExpiresIn_StillConnects_AndTheGrantedScopeIsReported()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { OmitExpiresIn = true, GrantedScopeOverride = "mcp:tools" });
        var server = await h.SaveServerAsync("no-expiry", scopes: "mcp:tools mcp:admin");

        var status = await h.ConnectAsync(server.Id);

        Assert.Equal(McpOAuthConnectionStatus.Connected, status.Status);
        Assert.Null(status.AccessTokenExpiresAt);
        Assert.Equal(["mcp:tools"], status.Scopes);
    }

    [Fact]
    public async Task Disconnect_RevokesBestEffort_DeletesTheTokenAndKeepsAPublicClient()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("disconnect");
        await h.ConnectAsync(server.Id);

        var status = await h.Flow.DisconnectAsync(McpOAuthHarness.Tenant, McpOAuthHarness.Admin, server.Id, TestContext.Current.CancellationToken);

        Assert.Equal(McpOAuthConnectionStatus.NotConnected, status.Status);
        Assert.True(h.Fake.RevokeCount >= 1);
        Assert.Null(await h.Secrets.GetAsync(McpOAuthHarness.Tenant, McpOAuthSecretKeys.Token(server.Id, McpOAuthHarness.Tenant), TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<Exception>(() => h.Management.DiscoverMcpToolsAsync(server.Id, McpOAuthHarness.Tenant, TestContext.Current.CancellationToken).AsTask());
        Assert.Contains(await h.Audit.ListAsync(McpOAuthHarness.Tenant, null, 100, TestContext.Current.CancellationToken), e => e.Action == SecurityAuditAction.McpOAuthDisconnected);
    }

    [Fact]
    public async Task ARevokeThatFails_DoesNotBlockTheDisconnect()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { RevokeStatus = 500 });
        var server = await h.SaveServerAsync("revoke-fails");
        await h.ConnectAsync(server.Id);

        var status = await h.Flow.DisconnectAsync(McpOAuthHarness.Tenant, McpOAuthHarness.Admin, server.Id, TestContext.Current.CancellationToken);

        Assert.Equal(McpOAuthConnectionStatus.NotConnected, status.Status);
        Assert.True(h.Fake.RevokeCount >= 1);
    }

    [Fact]
    public async Task ChangingTheUrl_DropsTheConnection_BecauseATokenIsBoundToItsResource()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("moved");
        await h.ConnectAsync(server.Id);

        await h.Management.UpdateMcpServerAsync(
            server.Id,
            McpOAuthHarness.Tenant,
            new SaveMcpServerCommand("moved", string.Empty, null, null, true)
            {
                Transport = "http",
                Url = h.Fake.Origin + "/mcp-v2",
                OAuth = new McpOAuthSettings(null, null, null, McpOAuthRegistrationMode.Auto)
            },
            TestContext.Current.CancellationToken);

        var remaining = await h.ConnectionAsync(server.Id);
        Assert.True(remaining is null || remaining.Status != McpOAuthConnectionStatus.Connected);
        Assert.True(h.Fake.RevokeCount >= 1);
    }

    [Fact]
    public async Task AnOAuthBlock_IsRefused_WithAnotherCredential_OnStdio_AndWhileTheSwitchIsOff()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAnyAsync<ArgumentException>(() => h.Management.CreateMcpServerAsync(
            McpOAuthHarness.Tenant,
            new SaveMcpServerCommand("mixed", string.Empty, null, null, true)
            {
                Transport = "http",
                Url = h.Fake.McpUrl,
                Authentication = new ApiToolAuthentication(ApiToolAuthenticationType.Bearer, "key", null),
                OAuth = new McpOAuthSettings(null, null, null, McpOAuthRegistrationMode.Auto)
            },
            ct).AsTask());
        await Assert.ThrowsAnyAsync<ArgumentException>(() => h.Management.CreateMcpServerAsync(
            McpOAuthHarness.Tenant,
            new SaveMcpServerCommand("stdio", "dotnet", null, null, true)
            {
                OAuth = new McpOAuthSettings(null, null, null, McpOAuthRegistrationMode.Auto)
            },
            ct).AsTask());

        await using var off = McpOAuthHarness.Create(new FakeOAuthServer(), s => s["Lari:Runtime:Mcp:OAuth:Enabled"] = "false");
        await Assert.ThrowsAnyAsync<ArgumentException>(() => off.SaveServerAsync("off"));
    }

    [Fact]
    public async Task AReservedSecretKey_CannotBeNamedAsAClientSecretOrResolvedThroughAPlaceholder()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var secrets = h.Services.GetRequiredService<Lari.AI.Runtime.Integrations.IntegrationSecrets>();
        await secrets.StoreOAuthAsync(
            McpOAuthHarness.Tenant,
            McpOAuthSecretKeys.Token(Guid.NewGuid(), McpOAuthHarness.Tenant),
            new McpOAuthTokenSet("a", "r", null, "Bearer", 0),
            TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => h.SaveServerAsync("reserved", clientId: "c", clientSecretKey: "mcp-oauth/abc/x"));
        await Assert.ThrowsAnyAsync<Exception>(() => secrets.ResolveAsync(McpOAuthHarness.Tenant, "mcp-oauth/abc/x", TestContext.Current.CancellationToken).AsTask());
    }
}

/// <summary>Token lifetime: proactive refresh, rotation, concurrency, failure handling and the reactive 401 retry.</summary>
public sealed class McpOAuthRefreshTests
{
    [Fact]
    public async Task ATokenInsideTheSkew_IsRefreshedBeforeUse_AndTheRotatedRefreshTokenIsStored()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { AccessTokenLifetimeSeconds = 30 });
        var server = await h.SaveServerAsync("skew");
        await h.ConnectAsync(server.Id);
        var firstAccess = h.Fake.LastAccessToken;
        var firstRefresh = h.Fake.LastRefreshToken;
        h.Fake.AccessTokenLifetimeSeconds = 3600;

        var token = await h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, await h.ServerAsync(server.Id), TestContext.Current.CancellationToken);

        Assert.NotEqual(firstAccess, token);
        Assert.Equal(h.Fake.LastAccessToken, token);
        Assert.NotEqual(firstRefresh, h.Fake.LastRefreshToken);
        Assert.Equal(1, h.Fake.TokenRequestCount("refresh_token"));
        Assert.NotNull(h.Fake.LastRefreshToken);

        var again = await h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, await h.ServerAsync(server.Id), TestContext.Current.CancellationToken);
        Assert.Equal(token, again);
        Assert.Equal(1, h.Fake.TokenRequestCount("refresh_token"));
        Assert.Equal(McpOAuthConnectionStatus.Connected, (await h.ConnectionAsync(server.Id))!.Status);
    }

    [Fact]
    public async Task TheRefreshSkewIsConfigurable()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { AccessTokenLifetimeSeconds = 30 }, s => s["Lari:Runtime:Mcp:OAuth:RefreshSkewSeconds"] = "0");
        var server = await h.SaveServerAsync("no-skew");
        await h.ConnectAsync(server.Id);

        await h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, await h.ServerAsync(server.Id), TestContext.Current.CancellationToken);

        Assert.Equal(0, h.Fake.TokenRequestCount("refresh_token"));
    }

    [Fact]
    public async Task ConcurrentCallsInsideTheSkew_RefreshOnce()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { AccessTokenLifetimeSeconds = 30 });
        var server = await h.SaveServerAsync("concurrent");
        await h.ConnectAsync(server.Id);
        h.Fake.AccessTokenLifetimeSeconds = 3600;
        h.Fake.TokenDelayMilliseconds = 200;
        var record = await h.ServerAsync(server.Id);

        var tokens = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            Task.Run(async () => await h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, record, TestContext.Current.CancellationToken))));

        Assert.Equal(1, h.Fake.TokenRequestCount("refresh_token"));
        Assert.Single(tokens.Distinct());
    }

    [Fact]
    public async Task ARefreshTheAuthorizationServerRefuses_NeedsAuthorization_AuditsOnce_AndAsksTheAdministrator()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { AccessTokenLifetimeSeconds = 30 });
        var server = await h.SaveServerAsync("invalid-grant");
        await h.ConnectAsync(server.Id);
        h.Fake.RefreshFailure = "invalid_grant";
        var record = await h.ServerAsync(server.Id);

        await Assert.ThrowsAsync<McpOAuthAuthorizationRequiredException>(
            async () => await h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, record, TestContext.Current.CancellationToken));

        var connection = await h.ConnectionAsync(server.Id);
        Assert.Equal(McpOAuthConnectionStatus.NeedsAuthorization, connection!.Status);
        var entries = await h.Audit.ListAsync(McpOAuthHarness.Tenant, null, 100, TestContext.Current.CancellationToken);
        Assert.Single(entries, e => e.Action == SecurityAuditAction.McpOAuthReauthorizationRequired);
        Assert.DoesNotContain(entries, e => e.Detail.Contains(h.Fake.LastRefreshToken!, StringComparison.Ordinal));

        await Assert.ThrowsAsync<McpOAuthAuthorizationRequiredException>(
            async () => await h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, record, TestContext.Current.CancellationToken));
        Assert.Equal(1, h.Fake.TokenRequestCount("refresh_token"));
    }

    [Fact]
    public async Task ARefreshTokenThatAnotherNodeRotatedMeanwhile_IsReadAgainInsteadOfAskingForANewAuthorization()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { AccessTokenLifetimeSeconds = 30 });
        var server = await h.SaveServerAsync("rotated-elsewhere");
        await h.ConnectAsync(server.Id);
        var record = await h.ServerAsync(server.Id);
        var connection = (await h.ConnectionAsync(server.Id))!;
        h.Fake.RefreshFailure = "invalid_grant";
        h.Fake.TokenDelayMilliseconds = 500;

        var call = Task.Run(async () => await h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, record, TestContext.Current.CancellationToken));
        await Task.Delay(150, TestContext.Current.CancellationToken);
        // Another replica refreshed first and stored the rotated tokens while this one waited for the answer.
        await h.Services.GetRequiredService<IntegrationSecrets>().StoreOAuthAsync(
            McpOAuthHarness.Tenant,
            connection.TokenSecretKey!,
            new McpOAuthTokenSet("rotated-access", "rotated-refresh", DateTimeOffset.UtcNow.AddHours(1), "Bearer", 0),
            TestContext.Current.CancellationToken);

        Assert.Equal("rotated-access", await call);
        Assert.Equal(McpOAuthConnectionStatus.Connected, (await h.ConnectionAsync(server.Id))!.Status);
    }

    [Fact]
    public async Task AFailedWriteOfTheRefreshedToken_IsRepeatedBeforeGivingUp()
    {
        var flaky = new FlakySecretStore();
        await using var h = McpOAuthHarness.Create(
            new FakeOAuthServer { AccessTokenLifetimeSeconds = 30 }, configureServices: s => s.AddSingleton<ISecretStore>(flaky));
        var server = await h.SaveServerAsync("flaky-store");
        await h.ConnectAsync(server.Id);
        var record = await h.ServerAsync(server.Id);
        h.Fake.AccessTokenLifetimeSeconds = 3600;

        flaky.FailUpserts = 2;
        var token = await h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, record, TestContext.Current.CancellationToken);

        Assert.Equal(h.Fake.LastAccessToken, token);
        Assert.Equal(0, flaky.FailUpserts);
    }

    [Fact]
    public async Task ARefreshedTokenThatCannotBeWrittenAtAll_FailsWithoutDroppingTheConnection()
    {
        var flaky = new FlakySecretStore();
        await using var h = McpOAuthHarness.Create(
            new FakeOAuthServer { AccessTokenLifetimeSeconds = 30 }, configureServices: s => s.AddSingleton<ISecretStore>(flaky));
        var server = await h.SaveServerAsync("broken-store");
        await h.ConnectAsync(server.Id);
        var record = await h.ServerAsync(server.Id);

        flaky.FailUpserts = 100;
        await Assert.ThrowsAsync<McpOAuthException>(
            async () => await h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, record, TestContext.Current.CancellationToken));

        Assert.Equal(McpOAuthConnectionStatus.Connected, (await h.ConnectionAsync(server.Id))!.Status);
    }

    [Fact]
    public async Task ADisconnectDuringARefresh_LeavesTheServerDisconnected()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { AccessTokenLifetimeSeconds = 30, AdvertiseRevocation = false });
        var server = await h.SaveServerAsync("disconnect-race");
        await h.ConnectAsync(server.Id);
        var record = await h.ServerAsync(server.Id);
        var tokenKey = (await h.ConnectionAsync(server.Id))!.TokenSecretKey!;
        h.Fake.TokenDelayMilliseconds = 1000;

        var refresh = h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, record, TestContext.Current.CancellationToken).AsTask();
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await h.Flow.DisconnectAsync(McpOAuthHarness.Tenant, McpOAuthHarness.Admin, server.Id, TestContext.Current.CancellationToken);
        await Record.ExceptionAsync(async () => await refresh);

        Assert.NotEqual(McpOAuthConnectionStatus.Connected, (await h.ConnectionAsync(server.Id))?.Status ?? McpOAuthConnectionStatus.NotConnected);
        Assert.Null(await h.Secrets.GetAsync(McpOAuthHarness.Tenant, tokenKey, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ACallerThatGoesAwayAfterTheRefreshWasSent_DoesNotLoseTheRotatedToken()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { AccessTokenLifetimeSeconds = 30 });
        var server = await h.SaveServerAsync("aborted-caller");
        await h.ConnectAsync(server.Id);
        var record = await h.ServerAsync(server.Id);
        h.Fake.AccessTokenLifetimeSeconds = 3600;
        h.Fake.TokenDelayMilliseconds = 1000;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var refresh = h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, record, caller.Token).AsTask();
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await caller.CancelAsync();

        var token = await refresh;

        Assert.Equal(h.Fake.LastAccessToken, token);
        Assert.NotNull((await h.ConnectionAsync(server.Id))!.LastRefreshAt);
        Assert.Equal(McpOAuthConnectionStatus.Connected, (await h.ConnectionAsync(server.Id))!.Status);
    }

    // The same without the lock: another replica removed the connection while this one was waiting for the authorization server.
    [Theory]
    [InlineData(null)]
    [InlineData("invalid_grant")]
    public async Task ARefreshThatFinishesAfterTheConnectionWasRemoved_WritesNothingBack(string? failure)
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { AccessTokenLifetimeSeconds = 30 });
        var server = await h.SaveServerAsync("removed-meanwhile");
        await h.ConnectAsync(server.Id);
        var record = await h.ServerAsync(server.Id);
        var tokenKey = (await h.ConnectionAsync(server.Id))!.TokenSecretKey!;
        h.Fake.TokenDelayMilliseconds = 1000;
        h.Fake.RefreshFailure = failure;

        var refresh = h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, record, TestContext.Current.CancellationToken).AsTask();
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await h.Secrets.DeleteAsync(McpOAuthHarness.Tenant, tokenKey, TestContext.Current.CancellationToken);
        await h.Store.DeleteConnectionAsync(
            McpOAuthHarness.Tenant, server.Id, McpOAuthTokenService.SubjectFor(McpOAuthHarness.Tenant), TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<McpOAuthAuthorizationRequiredException>(async () => await refresh);

        Assert.Null(await h.ConnectionAsync(server.Id));
        Assert.Null(await h.Secrets.GetAsync(McpOAuthHarness.Tenant, tokenKey, TestContext.Current.CancellationToken));
    }

    private sealed class FlakySecretStore : ISecretStore
    {
        private readonly InMemorySecretStore _inner = new();

        public int FailUpserts { get; set; }

        public ValueTask<SecretRecord?> GetAsync(string tenantId, string key, CancellationToken cancellationToken = default)
            => _inner.GetAsync(tenantId, key, cancellationToken);

        public ValueTask<IReadOnlyList<SecretRecord>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
            => _inner.ListAsync(tenantId, cancellationToken);

        public ValueTask UpsertAsync(SecretRecord secret, CancellationToken cancellationToken = default)
        {
            if (FailUpserts > 0)
            {
                FailUpserts--;
                throw new IOException("The secret store is not reachable.");
            }

            return _inner.UpsertAsync(secret, cancellationToken);
        }

        public ValueTask<bool> DeleteAsync(string tenantId, string key, CancellationToken cancellationToken = default)
            => _inner.DeleteAsync(tenantId, key, cancellationToken);
    }

    [Fact]
    public async Task ATransientRefreshFailure_ChangesNothing_AndIsNotRetriedBeforeTheSpacing()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { AccessTokenLifetimeSeconds = 30 });
        var server = await h.SaveServerAsync("transient");
        await h.ConnectAsync(server.Id);
        h.Fake.RefreshFailure = "500";
        var record = await h.ServerAsync(server.Id);

        await Assert.ThrowsAnyAsync<Exception>(async () => await h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, record, TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<Exception>(async () => await h.Tokens.GetAccessTokenAsync(McpOAuthHarness.Tenant, record, TestContext.Current.CancellationToken));

        Assert.Equal(1, h.Fake.TokenRequestCount("refresh_token"));
        Assert.Equal(McpOAuthConnectionStatus.Connected, (await h.ConnectionAsync(server.Id))!.Status);
        Assert.DoesNotContain(
            await h.Audit.ListAsync(McpOAuthHarness.Tenant, null, 100, TestContext.Current.CancellationToken),
            e => e.Action == SecurityAuditAction.McpOAuthReauthorizationRequired);
    }

    [Fact]
    public async Task A401_IsAnsweredWithOneRefreshAndOneRetry()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("retry-401");
        await h.ConnectAsync(server.Id);
        var before = h.Fake.LastAccessToken;
        h.Fake.RevokeAllAccessTokens();

        var tools = (await h.Management.DiscoverMcpToolsAsync(server.Id, McpOAuthHarness.Tenant, TestContext.Current.CancellationToken)).Tools;

        Assert.Contains(tools, tool => tool.SourceName == "echo");
        Assert.Equal(1, h.Fake.TokenRequestCount("refresh_token"));
        Assert.NotEqual(before, h.Fake.LastAccessToken);
    }

    [Fact]
    public async Task A401ThatPersistsAfterTheRefresh_IsNotRetriedAgain()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("retry-once");
        await h.ConnectAsync(server.Id);
        h.Fake.RequiredMcpScope = null;
        h.Fake.RefreshFailure = "invalid_grant";
        h.Fake.RevokeAllAccessTokens();

        await Assert.ThrowsAnyAsync<Exception>(() => h.Management.DiscoverMcpToolsAsync(server.Id, McpOAuthHarness.Tenant, TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(1, h.Fake.TokenRequestCount("refresh_token"));
        Assert.Equal(McpOAuthConnectionStatus.NeedsAuthorization, (await h.ConnectionAsync(server.Id))!.Status);
    }

    [Fact]
    public async Task AnInsufficientScope403_AsksForAnAuthorizationWithMoreScope()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("scope", scopes: "mcp:tools");
        await h.ConnectAsync(server.Id);
        h.Fake.RequiredMcpScope = "mcp:admin";

        await Assert.ThrowsAnyAsync<Exception>(() => h.Management.DiscoverMcpToolsAsync(server.Id, McpOAuthHarness.Tenant, TestContext.Current.CancellationToken).AsTask());

        var status = await h.Flow.GetStatusAsync(McpOAuthHarness.Tenant, server.Id, TestContext.Current.CancellationToken);
        Assert.Equal(McpOAuthConnectionStatus.NeedsAuthorization, status.Status);
        Assert.Contains("mcp:admin", status.RequiredScopes);
    }

    [Fact]
    public async Task EveryReconnect_GetsANewConnectionId_SoAPooledSessionOfAnEarlierGrantIsNotReused()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("connection-id");
        await h.ConnectAsync(server.Id);
        var first = (await h.ConnectionAsync(server.Id))!.ConnectionId;

        await h.ConnectAsync(server.Id);

        Assert.NotEqual(first, (await h.ConnectionAsync(server.Id))!.ConnectionId);
    }

    [Fact]
    public async Task TheLegacySseTransport_UsesTheSameTokenAndRefresh()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer());
        var server = await h.SaveServerAsync("sse", transport: "sse");
        await h.ConnectAsync(server.Id);
        h.Fake.RevokeAllAccessTokens();

        var tools = (await h.Management.DiscoverMcpToolsAsync(server.Id, McpOAuthHarness.Tenant, TestContext.Current.CancellationToken)).Tools;

        Assert.Contains(tools, tool => tool.SourceName == "echo");
        Assert.Equal(1, h.Fake.TokenRequestCount("refresh_token"));
    }
}

/// <summary>The per-connection gates and failure times of the token service do not outlive the work they guard.</summary>
public sealed class McpOAuthTokenServiceBookkeepingTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static McpOAuthTokenService ServiceOver(McpOAuthHarness h, Clock clock)
        => new(
            h.Services.GetRequiredService<Lari.AI.Runtime.Integrations.Mcp.McpRemoteOptions>().OAuth,
            h.Store,
            h.Services.GetService<IntegrationSecrets>() ?? new IntegrationSecrets(),
            h.Services.GetRequiredService<McpOAuthTokenClient>(),
            h.Services.GetRequiredService<McpOAuthAuditor>(),
            clock: clock);

    [Fact]
    public async Task AfterRefreshesOfManyConnections_NoGateIsKept()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { AccessTokenLifetimeSeconds = 30 });
        var clock = new Clock(DateTimeOffset.UtcNow);
        var service = ServiceOver(h, clock);
        for (var index = 0; index < 5; index++)
        {
            var server = await h.SaveServerAsync($"gate-{index}");
            await h.ConnectAsync(server.Id);
            h.Fake.AccessTokenLifetimeSeconds = 3600;
            await service.GetAccessTokenAsync(McpOAuthHarness.Tenant, await h.ServerAsync(server.Id), TestContext.Current.CancellationToken);
            h.Fake.AccessTokenLifetimeSeconds = 30;
        }

        Assert.Equal(0, service.TrackedRefreshKeys);
    }

    [Fact]
    public async Task AFailureTimeOlderThanTheSpacing_IsDroppedAtTheNextRefresh()
    {
        await using var h = McpOAuthHarness.Create(new FakeOAuthServer { AccessTokenLifetimeSeconds = 30 });
        var clock = new Clock(DateTimeOffset.UtcNow);
        var service = ServiceOver(h, clock);
        var failing = await h.SaveServerAsync("failing");
        await h.ConnectAsync(failing.Id);
        h.Fake.RefreshFailure = "500";
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await service.GetAccessTokenAsync(McpOAuthHarness.Tenant, await h.ServerAsync(failing.Id), TestContext.Current.CancellationToken));
        Assert.Equal(1, service.TrackedRefreshKeys);

        clock.Now = clock.Now.AddSeconds(McpOAuthTokenService.MinimumRetrySpacing.TotalSeconds + 1);
        h.Fake.RefreshFailure = null;
        var other = await h.SaveServerAsync("other");
        await h.ConnectAsync(other.Id);
        h.Fake.AccessTokenLifetimeSeconds = 3600;
        await service.GetAccessTokenAsync(McpOAuthHarness.Tenant, await h.ServerAsync(other.Id), TestContext.Current.CancellationToken);

        Assert.Equal(0, service.TrackedRefreshKeys);
    }
}
