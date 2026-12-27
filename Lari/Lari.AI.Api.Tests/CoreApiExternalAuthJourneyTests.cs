using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiExternalAuthJourneyTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ExternalAuthStartRejectsUnknownUnconfiguredDisabledAndInactiveTenantsOverHttp()
    {
        await using var unconfiguredFactory = new CoreApiFactory();
        using var unconfiguredClient = unconfiguredFactory.CreateClient();

        using var unknownProvider = await unconfiguredClient.GetAsync(
            "/api/auth/external/saml",
            TestContext.Current.CancellationToken);
        using var missingCredentials = await unconfiguredClient.GetAsync(
            "/api/auth/external/google",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknownProvider.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missingCredentials.StatusCode);

        using var backchannel = new FakeOAuthBackchannelHandler("Google", OAuthIdentityMode.Verified);
        var codeStore = new RecordingExternalSignInCodeStore(new InMemoryExternalSignInCodeStore());
        await using var factory = CreateOAuthFactory("Google", backchannel, codeStore);
        using var client = CreateNoRedirectClient(factory);
        var (tenantAId, _, suspendedTenantId) = await PrepareMultiTenantProviderHostAsync(
            client,
            factory,
            "Google");

        using var disabledProvider = await client.GetAsync(
            $"/api/auth/external/google?tenantId={Uri.EscapeDataString(tenantAId)}",
            TestContext.Current.CancellationToken);
        using var unknownTenant = await client.GetAsync(
            "/api/auth/external/google?tenantId=not-provisioned",
            TestContext.Current.CancellationToken);
        using var suspendedTenant = await client.GetAsync(
            $"/api/auth/external/google?tenantId={Uri.EscapeDataString(suspendedTenantId)}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, disabledProvider.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownTenant.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, suspendedTenant.StatusCode);
        Assert.Empty(backchannel.RequestUris);
    }

    [Theory]
    [InlineData("Google", "google", "/signin-google", "google.user@example.test")]
    [InlineData("GitHub", "github", "/signin-github", "github.user@example.test")]
    public async Task VerifiedProviderCallbackPreservesTenantAndExchangesHashedCodeOnce(
        string scheme,
        string routeProvider,
        string callbackPath,
        string email)
    {
        using var backchannel = new FakeOAuthBackchannelHandler(scheme, OAuthIdentityMode.Verified);
        var codeStore = new RecordingExternalSignInCodeStore(new InMemoryExternalSignInCodeStore());
        await using var factory = CreateOAuthFactory(scheme, backchannel, codeStore);
        using var client = CreateNoRedirectClient(factory);
        var (_, targetTenantId, _) = await PrepareMultiTenantProviderHostAsync(client, factory, scheme);
        await EnableProviderForTenantAsync(factory, targetTenantId, scheme);

        var challenge = await client.GetAsync(
            $"/api/auth/external/{routeProvider}?tenantId={Uri.EscapeDataString(targetTenantId)}",
            TestContext.Current.CancellationToken);
        using (challenge)
        {
            Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
            var authorizationUri = RequireLocation(challenge);
            Assert.Equal($"{routeProvider.ToLowerInvariant()}.oauth.test", authorizationUri.Host);
            var state = QueryHelpers.ParseQuery(authorizationUri.Query)["state"].ToString();
            Assert.False(string.IsNullOrWhiteSpace(state));
            Assert.DoesNotContain(targetTenantId, state, StringComparison.Ordinal);

            using var providerCallback = await client.GetAsync(
                QueryHelpers.AddQueryString(
                    callbackPath,
                    new Dictionary<string, string?>
                    {
                        ["code"] = "deterministic-authorization-code",
                        ["state"] = state
                    }),
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Redirect, providerCallback.StatusCode);
            var completionUri = RequireLocation(providerCallback);
            Assert.True(
                completionUri.AbsolutePath == "/api/auth/external/complete/" + scheme,
                $"OAuth callback redirected to '{completionUri}'.");

            using var completedSignIn = await client.GetAsync(completionUri, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Redirect, completedSignIn.StatusCode);
            var frontendUri = RequireLocation(completedSignIn);
            Assert.Equal("https://frontend.test/auth", frontendUri.GetLeftPart(UriPartial.Path));
            var rawCode = QueryHelpers.ParseQuery(frontendUri.Fragment.Replace('#', '?'))["oauthCode"].ToString();
            Assert.False(string.IsNullOrWhiteSpace(rawCode));

            var storedCode = Assert.IsType<ExternalSignInCode>(codeStore.LastStoredCode);
            Assert.Equal(targetTenantId, storedCode.TenantId);
            Assert.Equal(PasswordAuthenticationService.ExternalSignInCodeKey(rawCode), storedCode.CodeHash);
            Assert.NotEqual(rawCode, storedCode.CodeHash);
            Assert.InRange(
                (storedCode.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds,
                1,
                TimeSpan.FromMinutes(2).TotalSeconds);

            using var exchange = await client.PostAsJsonAsync(
                "/api/auth/external/exchange",
                new { code = rawCode },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, exchange.StatusCode);
            var session = await exchange.Content.ReadFromJsonAsync<SessionResult>(
                JsonOptions,
                TestContext.Current.CancellationToken);
            Assert.False(string.IsNullOrWhiteSpace(session?.AccessToken));
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", session!.AccessToken);

            var profile = await client.GetFromJsonAsync<JsonElement>(
                "/api/auth/me",
                JsonOptions,
                TestContext.Current.CancellationToken);
            Assert.Equal(targetTenantId, profile.GetProperty("tenantId").GetString());
            Assert.Equal(email, profile.GetProperty("email").GetString());

            using var replay = await client.PostAsJsonAsync(
                "/api/auth/external/exchange",
                new { code = rawCode },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        }

        Assert.NotEmpty(backchannel.RequestUris);
        Assert.All(backchannel.RequestUris, requestUri =>
            Assert.Contains(requestUri.Host, new[] { "google.oauth.test", "github.oauth.test", "api.github.com" }));
    }

    [Theory]
    [InlineData("Google", "google", "/signin-google", OAuthIdentityMode.UnverifiedEmail)]
    [InlineData("Google", "google", "/signin-google", OAuthIdentityMode.MissingSubject)]
    [InlineData("GitHub", "github", "/signin-github", OAuthIdentityMode.UnverifiedEmail)]
    [InlineData("GitHub", "github", "/signin-github", OAuthIdentityMode.MissingSubject)]
    public async Task ProviderCallbackRejectsUnverifiedEmailOrMissingSubjectAndRedirectsToConfiguredFrontend(
        string scheme,
        string routeProvider,
        string callbackPath,
        OAuthIdentityMode identityMode)
    {
        using var backchannel = new FakeOAuthBackchannelHandler(scheme, identityMode);
        var codeStore = new RecordingExternalSignInCodeStore(new InMemoryExternalSignInCodeStore());
        await using var factory = CreateOAuthFactory(scheme, backchannel, codeStore);
        using var client = CreateNoRedirectClient(factory);
        var tenantId = await BootstrapTenantAsync(client);
        await EnableProviderForTenantAsync(factory, tenantId, scheme);

        var challenge = await client.GetAsync(
            $"/api/auth/external/{routeProvider}?tenantId={Uri.EscapeDataString(tenantId)}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var state = QueryHelpers.ParseQuery(RequireLocation(challenge).Query)["state"].ToString();

        using var providerCallback = await client.GetAsync(
            QueryHelpers.AddQueryString(
                callbackPath,
                new Dictionary<string, string?>
                {
                    ["code"] = "deterministic-authorization-code",
                    ["state"] = state
                }),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, providerCallback.StatusCode);
        var callbackRedirect = RequireLocation(providerCallback);
        Assert.True(
            callbackRedirect.AbsolutePath == "/api/auth/external/complete/" + scheme,
            $"OAuth callback redirected to '{callbackRedirect}'.");
        using var completion = await client.GetAsync(
            callbackRedirect,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, completion.StatusCode);
        var errorRedirect = RequireLocation(completion);
        Assert.Equal("https://frontend.test/auth", errorRedirect.GetLeftPart(UriPartial.Path));
        Assert.False(string.IsNullOrWhiteSpace(QueryHelpers.ParseQuery(errorRedirect.Query)["oauthError"].ToString()));
        Assert.Null(codeStore.LastStoredCode);

        var accounts = factory.Services.GetRequiredService<IUserAccessStore>();
        var expectedEmail = scheme == "Google" ? "google.user@example.test" : "github.user@example.test";
        Assert.Null(await accounts.GetByEmailAsync(tenantId, expectedEmail, TestContext.Current.CancellationToken));
        Assert.NotEmpty(backchannel.RequestUris);
    }

    [Theory]
    [InlineData("Google", "google", "/signin-google")]
    [InlineData("GitHub", "github", "/signin-github")]
    public async Task ProviderDeniedCallbackRedirectsToConfiguredFrontendWithoutExchangingCode(
        string scheme,
        string routeProvider,
        string callbackPath)
    {
        using var backchannel = new FakeOAuthBackchannelHandler(scheme, OAuthIdentityMode.Verified);
        var codeStore = new RecordingExternalSignInCodeStore(new InMemoryExternalSignInCodeStore());
        await using var factory = CreateOAuthFactory(scheme, backchannel, codeStore);
        using var client = CreateNoRedirectClient(factory);
        var tenantId = await BootstrapTenantAsync(client);
        await EnableProviderForTenantAsync(factory, tenantId, scheme);

        using var challenge = await client.GetAsync(
            $"/api/auth/external/{routeProvider}?tenantId={Uri.EscapeDataString(tenantId)}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var state = QueryHelpers.ParseQuery(RequireLocation(challenge).Query)["state"].ToString();

        using var providerDenied = await client.GetAsync(
            QueryHelpers.AddQueryString(
                callbackPath,
                new Dictionary<string, string?>
                {
                    ["error"] = "access_denied",
                    ["state"] = state
                }),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, providerDenied.StatusCode);
        var errorRedirect = RequireLocation(providerDenied);
        Assert.Equal("https://frontend.test/auth", errorRedirect.GetLeftPart(UriPartial.Path));
        Assert.False(string.IsNullOrWhiteSpace(QueryHelpers.ParseQuery(errorRedirect.Query)["oauthError"].ToString()));
        Assert.Empty(backchannel.RequestUris);
        Assert.Null(codeStore.LastStoredCode);
    }

    [Fact]
    public async Task ProviderDeniedCallbackRedirectsToDefaultFrontendWhenBaseUrlIsUnset()
    {
        using var backchannel = new FakeOAuthBackchannelHandler("Google", OAuthIdentityMode.Verified);
        var codeStore = new RecordingExternalSignInCodeStore(new InMemoryExternalSignInCodeStore());
        await using var factory = CreateOAuthFactory("Google", backchannel, codeStore, frontendBaseUrl: "");
        using var client = CreateNoRedirectClient(factory);
        var tenantId = await BootstrapTenantAsync(client);
        await EnableProviderForTenantAsync(factory, tenantId, "Google");

        using var challenge = await client.GetAsync(
            $"/api/auth/external/google?tenantId={Uri.EscapeDataString(tenantId)}",
            TestContext.Current.CancellationToken);
        var state = QueryHelpers.ParseQuery(RequireLocation(challenge).Query)["state"].ToString();

        using var providerDenied = await client.GetAsync(
            QueryHelpers.AddQueryString(
                "/signin-google",
                new Dictionary<string, string?> { ["error"] = "access_denied", ["state"] = state }),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Redirect, providerDenied.StatusCode);
        Assert.Equal("http://localhost:3000/", RequireLocation(providerDenied).GetLeftPart(UriPartial.Path));
    }

    [Fact]
    public async Task HttpExchangeRejectsAnExpiredExternalCode()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();
        const string rawCode = "expired-http-external-code";
        var codes = factory.Services.GetRequiredService<IExternalSignInCodeStore>();
        await codes.SetAsync(
            new ExternalSignInCode(
                PasswordAuthenticationService.ExternalSignInCodeKey(rawCode),
                "expired-tenant",
                "expired-user",
                DateTimeOffset.UtcNow.AddMinutes(-1)),
            TestContext.Current.CancellationToken);

        using var response = await client.PostAsJsonAsync(
            "/api/auth/external/exchange",
            new { code = rawCode },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static CoreApiFactory CreateOAuthFactory(
        string scheme,
        FakeOAuthBackchannelHandler backchannel,
        RecordingExternalSignInCodeStore codeStore,
        string frontendBaseUrl = "https://frontend.test/auth")
    {
        var providerPath = scheme.ToLowerInvariant();
        return new CoreApiFactory
        {
            Settings = new Dictionary<string, string?>
            {
                [$"Authentication:{scheme}:ClientId"] = "deterministic-client-id",
                [$"Authentication:{scheme}:ClientSecret"] = "deterministic-client-secret",
                ["Frontend:BaseUrl"] = frontendBaseUrl
            },
            TestServiceConfiguration = services =>
            {
                services.PostConfigure<OAuthOptions>(scheme, options =>
                {
                    options.AuthorizationEndpoint = $"https://{providerPath}.oauth.test/authorize";
                    options.TokenEndpoint = $"https://{providerPath}.oauth.test/token";
                    options.UserInformationEndpoint = scheme == "Google"
                        ? "https://google.oauth.test/userinfo"
                        : "https://github.oauth.test/user";
                    options.Backchannel = new HttpClient(backchannel, disposeHandler: false);
                });

                services.RemoveAll<IExternalSignInCodeStore>();
                services.AddSingleton<IExternalSignInCodeStore>(codeStore);
            }
        };
    }

    private static HttpClient CreateNoRedirectClient(CoreApiFactory factory)
        => factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true
        });

    private static async Task<(string TenantAId, string TenantBId, string SuspendedTenantId)>
        PrepareMultiTenantProviderHostAsync(
            HttpClient client,
            CoreApiFactory factory,
            string scheme)
    {
        var firstTenantId = await BootstrapTenantAsync(client);
        using var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new
            {
                tenantId = firstTenantId,
                identifier = "oauth-admin",
                password = "Valid-password-42!"
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var session = await login.Content.ReadFromJsonAsync<SessionResult>(
            JsonOptions,
            TestContext.Current.CancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(session?.AccessToken));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session!.AccessToken);

        using var enableMultiTenant = await client.PutAsJsonAsync(
            "/api/admin/tenants/mode",
            new { tenantMode = "MultiTenant" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, enableMultiTenant.StatusCode);

        var tenantAId = await CreateTenantAsync(client, "oauth-provider-disabled");
        var tenantBId = await CreateTenantAsync(client, "oauth-provider-target");
        var suspendedTenantId = await CreateTenantAsync(client, "oauth-provider-suspended");
        using var suspend = await client.PutAsJsonAsync(
            $"/api/admin/tenants/{suspendedTenantId}",
            new { status = "Suspended" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, suspend.StatusCode);
        await EnableProviderForTenantAsync(factory, tenantBId, scheme);
        return (tenantAId, tenantBId, suspendedTenantId);
    }

    private static async Task<string> BootstrapTenantAsync(HttpClient client)
    {
        const string tenantId = "default";
        using var bootstrap = await client.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new
            {
                tenantId,
                userName = "oauth-admin",
                email = $"oauth-admin-{Guid.NewGuid():N}@example.test",
                displayName = "OAuth Test Administrator",
                password = "Valid-password-42!"
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, bootstrap.StatusCode);
        return tenantId;
    }

    private static async Task<string> CreateTenantAsync(HttpClient client, string prefix)
    {
        var tenantId = $"{prefix}-{Guid.NewGuid():N}";
        using var response = await client.PostAsJsonAsync(
            "/api/admin/tenants",
            new { tenantId, displayName = tenantId },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return tenantId;
    }

    private static async Task EnableProviderForTenantAsync(
        CoreApiFactory factory,
        string tenantId,
        string scheme)
    {
        var settingsStore = factory.Services.GetRequiredService<ISystemSettingsStore>();
        var settings = await settingsStore.GetAsync(tenantId, TestContext.Current.CancellationToken);
        settings = scheme == "Google"
            ? settings with { SelfRegistrationEnabled = true, GoogleAuthenticationEnabled = true, UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = "oauth-e2e" }
            : settings with { SelfRegistrationEnabled = true, GitHubAuthenticationEnabled = true, UpdatedAt = DateTimeOffset.UtcNow, UpdatedBy = "oauth-e2e" };
        await settingsStore.UpsertAsync(settings, TestContext.Current.CancellationToken);
    }

    private static Uri RequireLocation(HttpResponseMessage response)
        => response.Headers.Location
            ?? throw new InvalidOperationException("Expected an HTTP redirect with a Location header.");

    private sealed record SessionResult(string AccessToken);

    public enum OAuthIdentityMode
    {
        Verified,
        UnverifiedEmail,
        MissingSubject
    }

    private sealed class RecordingExternalSignInCodeStore(IExternalSignInCodeStore inner)
        : IExternalSignInCodeStore
    {
        public ExternalSignInCode? LastStoredCode { get; private set; }

        public ValueTask SetAsync(ExternalSignInCode code, CancellationToken cancellationToken = default)
        {
            LastStoredCode = code;
            return inner.SetAsync(code, cancellationToken);
        }

        public ValueTask<ExternalSignInCode?> RedeemAsync(
            string codeHash,
            CancellationToken cancellationToken = default)
            => inner.RedeemAsync(codeHash, cancellationToken);
    }

    private sealed class FakeOAuthBackchannelHandler(
        string scheme,
        OAuthIdentityMode identityMode) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<Uri> _requestUris = new();

        public IReadOnlyCollection<Uri> RequestUris => _requestUris.ToArray();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requestUri = request.RequestUri
                ?? throw new InvalidOperationException("The OAuth backchannel request had no URI.");
            _requestUris.Enqueue(requestUri);

            var json = requestUri.AbsolutePath switch
            {
                "/token" => """{"access_token":"deterministic-access-token","token_type":"Bearer","expires_in":3600}""",
                "/userinfo" when scheme == "Google" => GoogleUserJson(),
                "/user" when scheme == "GitHub" => GitHubUserJson(),
                "/user/emails" when scheme == "GitHub" => GitHubEmailsJson(),
                _ => string.Empty
            };
            var status = string.IsNullOrEmpty(json) ? HttpStatusCode.NotFound : HttpStatusCode.OK;
            var response = new HttpResponseMessage(status);
            if (!string.IsNullOrEmpty(json))
            {
                response.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            return Task.FromResult(response);
        }

        private string GoogleUserJson()
        {
            var subject = identityMode == OAuthIdentityMode.MissingSubject
                ? string.Empty
                : "\"sub\":\"google-subject-1\",";
            var verified = identityMode == OAuthIdentityMode.UnverifiedEmail ? "false" : "true";
            return $"{{{subject}\"email\":\"google.user@example.test\",\"email_verified\":{verified},\"name\":\"Google Test User\"}}";
        }

        private string GitHubEmailsJson()
        {
            var verified = identityMode == OAuthIdentityMode.UnverifiedEmail ? "false" : "true";
            return $"[{{\"email\":\"github.user@example.test\",\"primary\":true,\"verified\":{verified}}}]";
        }

        private string GitHubUserJson()
        {
            var subject = identityMode == OAuthIdentityMode.MissingSubject
                ? string.Empty
                : "\"id\":123456,";
            return $"{{{subject}\"login\":\"l4ri-test-user\",\"name\":\"L4ri Test User\"}}";
        }
    }
}
