using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.OAuthServer;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Secrets.Ports;
using Lari.AI.Extensions.Web.OAuthServer;
using Lari.AI.Extensions.Web.RateLimiting;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Authorization;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class OAuthServerTests
{
    private const string Tenant = "t1";
    private const string Email = "ana@example.com";
    private const string Password = "correct-horse-battery-staple";
    private const string Redirect = "https://pitangui.amazon.com/api/skill/link/M123";
    private const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
    private const string Cookie = "__Host-lari-oauth";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryRouteAnswers404UntilTurnedOn()
    {
        var world = await World.CreateAsync(enabled: false);

        Assert.IsType<NotFoundResult>(await world.Controller().Authorize(Ct));
        Assert.IsType<NotFoundResult>(await world.Controller(form: []).Submit(Ct));
        Assert.IsType<NotFoundResult>(await world.Controller(form: []).Token(Ct));
        Assert.IsType<NotFoundResult>(await world.Controller(form: []).Revoke(Ct));
    }

    [Theory]
    [InlineData("https://pitangui.amazon.com/api/skill/link/M123/")]
    [InlineData("https://pitangui.amazon.com/api/skill/link/M123?x=1")]
    [InlineData("https://pitangui.amazon.com/api/skill/link/m123")]
    [InlineData("https://pitangui.amazon.com.evil.test/api/skill/link/M123")]
    [InlineData("https://evil.test/")]
    [InlineData("//evil.test")]
    [InlineData("javascript:alert(1)")]
    [InlineData("")]
    public async Task AnUnregisteredRedirectUriIsNeverRedirectedTo(string redirectUri)
    {
        var world = await World.CreateAsync();

        var result = await world.Controller(query: world.Query(("redirect_uri", redirectUri))).Authorize(Ct);

        var page = Assert.IsType<ContentResult>(result);
        Assert.Equal(400, page.StatusCode);
    }

    [Fact]
    public async Task AnUnknownClientIsNeverRedirected()
    {
        var world = await World.CreateAsync();

        var result = await world.Controller(query: world.Query(("client_id", "someone-else"))).Authorize(Ct);

        Assert.Equal(400, Assert.IsType<ContentResult>(result).StatusCode);
    }

    [Theory]
    [InlineData("response_type", "token", "unsupported_response_type")]
    [InlineData("scope", "admin", "invalid_scope")]
    [InlineData("code_challenge_method", "plain", "invalid_request")]
    [InlineData("code_challenge", "", "invalid_request")]
    public async Task BadParametersGoBackToTheRegisteredUriWithoutACode(string name, string value, string error)
    {
        var world = await World.CreateAsync();

        var redirect = Assert.IsType<RedirectResult>(await world.Controller(query: world.Query((name, value))).Authorize(Ct));

        Assert.StartsWith(Redirect + "?", redirect.Url, StringComparison.Ordinal);
        Assert.Contains("error=" + error, redirect.Url, StringComparison.Ordinal);
        Assert.DoesNotContain("code=", redirect.Url, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://pitangui.amazon.com/cb")]
    [InlineData("https://evil.test/cb")]
    [InlineData("https://user@pitangui.amazon.com/cb")]
    [InlineData("https://pitangui.amazon.com:8443/cb")]
    [InlineData("https://pitangui.amazon.com/*")]
    [InlineData("https://pitangui.amazon.com/cb#x")]
    public async Task OnlySafeRedirectUrisCanBeSaved(string uri)
    {
        var world = await World.CreateAsync();

        Assert.NotNull(world.Server.RedirectUriProblem(uri));
    }

    [Fact]
    public async Task LinkingNeedsPasswordSecondFactorAndConsentAndIssuesHashedTokens()
    {
        var world = await World.CreateAsync();

        var tokens = await world.LinkAsync();

        var principal = await world.Server.ValidateAsync(tokens.Access, "home.voice", Ct);
        Assert.Equal((Tenant, world.UserId), (principal!.TenantId, principal.UserId));
        Assert.Null(await world.Server.ValidateAsync(tokens.Access, "other", Ct));
        Assert.Null(await world.Server.ValidateAsync(tokens.Refresh, "home.voice", Ct));
        var grant = Assert.Single(await world.Store.ListGrantsAsync(Tenant, null, Ct));
        Assert.DoesNotContain(tokens.Access, grant.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(tokens.Refresh, grant.ToString(), StringComparison.Ordinal);
        // A linking token is not a console session.
        Assert.Null(await world.Authentication.GetAccessProfileAsync(tokens.Access, Ct));
    }

    [Fact]
    public async Task AnAccountWithoutASecondFactorCannotLink()
    {
        var world = await World.CreateAsync(secondFactor: false);
        var (transaction, cookie) = await world.StartAsync();

        var result = await world.PostAsync(cookie, ("transaction", transaction), ("action", "signin"), ("identifier", Email), ("password", Password));

        Assert.Equal(403, Assert.IsType<ContentResult>(result).StatusCode);
    }

    [Fact]
    public async Task ConsentCannotBeSkipped()
    {
        var world = await World.CreateAsync();
        var (transaction, cookie) = await world.StartAsync();

        var result = await world.PostAsync(cookie, ("transaction", transaction), ("action", "approve"));

        Assert.Equal(400, Assert.IsType<ContentResult>(result).StatusCode);
    }

    [Fact]
    public async Task AFormWithoutTheBrowserCookieIsRefused()
    {
        var world = await World.CreateAsync();
        var (transaction, _) = await world.StartAsync();

        var result = await world.PostAsync("another-browser", ("transaction", transaction), ("action", "signin"), ("identifier", Email), ("password", Password));

        Assert.Equal(400, Assert.IsType<ContentResult>(result).StatusCode);
    }

    [Fact]
    public async Task ACodeWorksOnceAndASecondUseUnlinksTheDevice()
    {
        var world = await World.CreateAsync();
        var code = await world.AuthorizeAsync();
        var tokens = World.Tokens(await world.ExchangeAsync(code));

        AssertError(await world.ExchangeAsync(code), "invalid_grant");

        Assert.Null(await world.Server.ValidateAsync(tokens.Access, "home.voice", Ct));
        AssertError(await world.RefreshAsync(tokens.Refresh), "invalid_grant");
        Assert.Contains(await world.Audit.ListAsync(Tenant, null, 100, Ct), entry => entry.Action == SecurityAuditAction.OAuthReplayDetected);
    }

    [Theory]
    [InlineData("code_verifier", "wrong-verifier-wrong-verifier-wrong-verifier")]
    [InlineData("code_verifier", "")]
    [InlineData("redirect_uri", "https://layla.amazon.com/api/skill/link/M123")]
    public async Task AWrongVerifierOrRedirectUriBurnsTheCode(string name, string value)
    {
        var world = await World.CreateAsync();
        var code = await world.AuthorizeAsync();

        AssertError(await world.ExchangeAsync(code, (name, value)), "invalid_grant");
        AssertError(await world.ExchangeAsync(code), "invalid_grant");
    }

    [Fact]
    public async Task ACodeExpires()
    {
        var world = await World.CreateAsync();
        var code = await world.AuthorizeAsync();
        world.Clock.Offset = TimeSpan.FromMinutes(3);

        AssertError(await world.ExchangeAsync(code), "invalid_grant");
    }

    [Fact]
    public async Task TheTokenRouteRefusesAWrongSecret()
    {
        var world = await World.CreateAsync();

        var result = await world.Controller(form:
        [
            ("grant_type", "refresh_token"), ("refresh_token", "x"), ("client_id", world.ClientId), ("client_secret", "wrong")
        ]).Token(Ct);

        Assert.Equal(401, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task TheClientMayAuthenticateWithTheBasicHeader()
    {
        var world = await World.CreateAsync();
        var code = await world.AuthorizeAsync();
        var controller = world.Controller(form:
        [
            ("grant_type", "authorization_code"), ("code", code), ("redirect_uri", Redirect), ("code_verifier", Verifier)
        ]);
        controller.Request.Headers.Authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{world.ClientId}:{world.Secret}"));

        Assert.IsType<OkObjectResult>(await controller.Token(Ct));
    }

    [Fact]
    public async Task RefreshRotatesAndAReplayedOldTokenUnlinksTheDevice()
    {
        var world = await World.CreateAsync();
        var first = await world.LinkAsync();

        var second = World.Tokens(await world.RefreshAsync(first.Refresh));
        Assert.NotEqual(first.Refresh, second.Refresh);
        Assert.Null(await world.Server.ValidateAsync(first.Access, "home.voice", Ct));

        // A retry right away is refused and changes nothing; later it is a stolen copy.
        AssertError(await world.RefreshAsync(first.Refresh), "invalid_grant");
        Assert.NotNull(await world.Server.ValidateAsync(second.Access, "home.voice", Ct));
        world.Clock.Offset = TimeSpan.FromMinutes(5);
        AssertError(await world.RefreshAsync(first.Refresh), "invalid_grant");

        Assert.Null(await world.Server.ValidateAsync(second.Access, "home.voice", Ct));
        AssertError(await world.RefreshAsync(second.Refresh), "invalid_grant");
    }

    [Fact]
    public async Task ATokenReplacedTwoRotationsAgoStillUnlinksTheDevice()
    {
        var world = await World.CreateAsync();
        var first = await world.LinkAsync();
        var second = World.Tokens(await world.RefreshAsync(first.Refresh));
        var third = World.Tokens(await world.RefreshAsync(second.Refresh));

        AssertError(await world.RefreshAsync(first.Refresh), "invalid_grant");

        Assert.Null(await world.Server.ValidateAsync(third.Access, "home.voice", Ct));
        AssertError(await world.RefreshAsync(third.Refresh), "invalid_grant");
    }

    [Fact]
    public async Task SigningOutEverywhereEndsOnlyThatUsersLinks()
    {
        var world = await World.CreateAsync();
        var tokens = await world.LinkAsync();

        await world.Server.RevokeUserDevicesAsync(Tenant, "someone-else", "Signed out everywhere.", Ct);
        Assert.NotNull(await world.Server.ValidateAsync(tokens.Access, "home.voice", Ct));
        await world.Server.RevokeUserDevicesAsync(Tenant, world.UserId, "Signed out everywhere.", Ct);

        Assert.Null(await world.Server.ValidateAsync(tokens.Access, "home.voice", Ct));
        AssertError(await world.RefreshAsync(tokens.Refresh), "invalid_grant");
    }

    [Fact]
    public async Task APasswordChangedOnTheConsentPageStopsTheLinking()
    {
        var world = await World.CreateAsync();
        var (transaction, cookie) = await world.StartAsync();
        var consent = await world.ReachConsentAsync(transaction, cookie);

        await world.Authentication.ChangePasswordAsync(Tenant, world.UserId, Password, "another-long-passphrase-42", Ct);
        var result = await world.PostAsync(cookie, ("transaction", consent), ("action", "approve"));

        Assert.Equal(400, Assert.IsType<ContentResult>(result).StatusCode);
    }

    [Fact]
    public async Task ADeactivatedUserActivatedAgainHasNoLinks()
    {
        var world = await World.CreateAsync();
        var tokens = await world.LinkAsync();

        await world.Users.SetActiveAsync(Tenant, world.UserId, false, DateTimeOffset.UtcNow, Ct);
        await world.Server.RevokeUserDevicesAsync(Tenant, world.UserId, "The user was deactivated.", Ct);
        await world.Users.SetActiveAsync(Tenant, world.UserId, true, DateTimeOffset.UtcNow, Ct);

        Assert.Null(await world.Server.ValidateAsync(tokens.Access, "home.voice", Ct));
        AssertError(await world.RefreshAsync(tokens.Refresh), "invalid_grant");
    }

    [Fact]
    public async Task ACodeIssuedBeforeSigningOutEverywhereIsRefused()
    {
        var world = await World.CreateAsync();
        var code = await world.AuthorizeAsync();

        await world.Server.RevokeUserDevicesAsync(Tenant, world.UserId, "Signed out everywhere.", Ct);

        AssertError(await world.ExchangeAsync(code), "invalid_grant");
    }

    [Fact]
    public async Task ACodeSentAgainWhileItsFirstUseStoresTheDeviceUnlinksIt()
    {
        var store = new PausingStore();
        var world = await World.CreateAsync(store: store);
        var code = await world.AuthorizeAsync();
        store.BeforeAdd = async () => AssertError(await world.ExchangeAsync(code), "invalid_grant");

        AssertError(await world.ExchangeAsync(code), "invalid_grant");

        Assert.Empty(await world.Server.ListDevicesAsync(Tenant, world.UserId, Ct));
    }

    [Fact]
    public async Task TheOwnerIsToldOfANewLinkedDevice()
    {
        var notifier = new Notifier();
        var world = await World.CreateAsync(notifier: notifier);

        await world.LinkAsync();

        var notice = await notifier.Sent.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal((Tenant, world.UserId, Email), (notice.TenantId, notice.UserId, notice.Email));
    }

    [Fact]
    public async Task AccessAndRefreshTokensExpire()
    {
        var world = await World.CreateAsync();
        var tokens = await world.LinkAsync();

        world.Clock.Offset = TimeSpan.FromMinutes(61);
        Assert.Null(await world.Server.ValidateAsync(tokens.Access, "home.voice", Ct));

        world.Clock.Offset = TimeSpan.FromDays(91);
        AssertError(await world.RefreshAsync(tokens.Refresh), "invalid_grant");
    }

    [Fact]
    public async Task AChangedPasswordEndsTheLink()
    {
        var world = await World.CreateAsync();
        var tokens = await world.LinkAsync();

        await world.Authentication.ChangePasswordAsync(Tenant, world.UserId, Password, "another-long-passphrase-42", Ct);

        Assert.Null(await world.Server.ValidateAsync(tokens.Access, "home.voice", Ct));
        AssertError(await world.RefreshAsync(tokens.Refresh), "invalid_grant");
    }

    [Fact]
    public async Task RevocationIsImmediateAndOnlyTheOwnerCanUnlink()
    {
        var world = await World.CreateAsync();
        var tokens = await world.LinkAsync();
        var device = Assert.Single(await world.Server.ListDevicesAsync(Tenant, world.UserId, Ct));

        Assert.False(await world.Server.RevokeDeviceAsync(Tenant, "someone-else", "someone-else", device.Id, Ct));
        Assert.False(await world.Server.RevokeDeviceAsync("t2", null, "admin", device.Id, Ct));
        Assert.True(await world.Server.RevokeDeviceAsync(Tenant, world.UserId, world.UserId, device.Id, Ct));

        Assert.Null(await world.Server.ValidateAsync(tokens.Access, "home.voice", Ct));
        AssertError(await world.RefreshAsync(tokens.Refresh), "invalid_grant");
        Assert.Empty(await world.Server.ListDevicesAsync(Tenant, world.UserId, Ct));
    }

    [Fact]
    public async Task TheRevokeRouteUnlinksAndAnswersUnknownTokensTheSame()
    {
        var world = await World.CreateAsync();
        var tokens = await world.LinkAsync();

        Assert.IsType<OkResult>(await world.Controller(form: world.WithClient(("token", "unknown"))).Revoke(Ct));
        Assert.NotNull(await world.Server.ValidateAsync(tokens.Access, "home.voice", Ct));
        Assert.IsType<OkResult>(await world.Controller(form: world.WithClient(("token", tokens.Refresh))).Revoke(Ct));
        Assert.Null(await world.Server.ValidateAsync(tokens.Access, "home.voice", Ct));
    }

    [Fact]
    public async Task NewClientCredentialsUnlinkEveryDevice()
    {
        var world = await World.CreateAsync();
        var tokens = await world.LinkAsync();

        await world.Server.CreateClientAsync(Tenant, "admin", Ct);

        Assert.Null(await world.Server.ValidateAsync(tokens.Access, "home.voice", Ct));
    }

    [Fact]
    public async Task RepeatedWrongPasswordsStopWorking()
    {
        var world = await World.CreateAsync();
        var (transaction, cookie) = await world.StartAsync();
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var page = Assert.IsType<ContentResult>(await world.PostAsync(
                cookie, ("transaction", transaction), ("action", "signin"), ("identifier", Email), ("password", "wrong-password-value")));
            transaction = World.Transaction(page);
        }

        var result = Assert.IsType<ContentResult>(await world.PostAsync(
            cookie, ("transaction", transaction), ("action", "signin"), ("identifier", Email), ("password", Password)));

        Assert.DoesNotContain("name=\"code\"", result.Content, StringComparison.Ordinal);
    }

    private static void AssertError(IActionResult result, string error)
    {
        var refused = Assert.IsType<ObjectResult>(result);
        Assert.Equal(400, refused.StatusCode);
        Assert.Contains(error, refused.Value!.ToString(), StringComparison.Ordinal);
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
    }

    private sealed class PlainEncryption : ISecretEncryptionService
    {
        public (string EncryptedValue, string Iv) Encrypt(string plainText) => (plainText, "iv");

        public string Decrypt(string encryptedValue, string iv) => encryptedValue;
    }

    private sealed class Notifier : IOAuthLinkNotifier
    {
        public TaskCompletionSource<OAuthLinkNotification> Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SendAsync(OAuthLinkNotification notification, CancellationToken cancellationToken = default)
        {
            Sent.TrySetResult(notification);
            return Task.CompletedTask;
        }
    }

    // Runs something between a code being spent and its device being stored.
    private sealed class PausingStore : IOAuthServerStore
    {
        private readonly InMemoryOAuthServerStore _inner = new();

        public Func<Task>? BeforeAdd { get; set; }

        public async ValueTask AddGrantAsync(OAuthLinkGrant grant, CancellationToken cancellationToken = default)
        {
            if (BeforeAdd is { } before)
            {
                BeforeAdd = null;
                await before();
            }

            await _inner.AddGrantAsync(grant, cancellationToken);
        }

        public ValueTask<OAuthLinkClient?> GetClientAsync(string clientId, CancellationToken cancellationToken = default)
            => _inner.GetClientAsync(clientId, cancellationToken);

        public ValueTask<OAuthLinkClient?> GetClientByTenantAsync(string tenantId, CancellationToken cancellationToken = default)
            => _inner.GetClientByTenantAsync(tenantId, cancellationToken);

        public ValueTask SaveClientAsync(OAuthLinkClient client, CancellationToken cancellationToken = default)
            => _inner.SaveClientAsync(client, cancellationToken);

        public ValueTask<OAuthLinkGrant?> GetGrantAsync(string tenantId, Guid id, CancellationToken cancellationToken = default)
            => _inner.GetGrantAsync(tenantId, id, cancellationToken);

        public ValueTask<OAuthLinkGrant?> FindByAccessTokenAsync(string hash, CancellationToken cancellationToken = default)
            => _inner.FindByAccessTokenAsync(hash, cancellationToken);

        public ValueTask<OAuthLinkGrant?> FindByRefreshTokenAsync(string hash, CancellationToken cancellationToken = default)
            => _inner.FindByRefreshTokenAsync(hash, cancellationToken);

        public ValueTask<OAuthLinkGrant?> FindByCodeAsync(string hash, CancellationToken cancellationToken = default)
            => _inner.FindByCodeAsync(hash, cancellationToken);

        public ValueTask<IReadOnlyList<OAuthLinkGrant>> ListGrantsAsync(string tenantId, string? userId, CancellationToken cancellationToken = default)
            => _inner.ListGrantsAsync(tenantId, userId, cancellationToken);

        public ValueTask<bool> TryReplaceGrantAsync(OAuthLinkGrant grant, long expectedVersion, CancellationToken cancellationToken = default)
            => _inner.TryReplaceGrantAsync(grant, expectedVersion, cancellationToken);

        public ValueTask SetUserMarkerAsync(string tenantId, string userId, string marker, CancellationToken cancellationToken = default)
            => _inner.SetUserMarkerAsync(tenantId, userId, marker, cancellationToken);

        public ValueTask<string?> GetUserMarkerAsync(string tenantId, string userId, CancellationToken cancellationToken = default)
            => _inner.GetUserMarkerAsync(tenantId, userId, cancellationToken);
    }

    private sealed class World
    {
        private ServiceProvider _services = null!;
        private string? _totpSecret;

        public Clock Clock { get; } = new();
        public IUserAccessStore Users => _services.GetRequiredService<IUserAccessStore>();
        public string UserId { get; private set; } = string.Empty;
        public string ClientId { get; private set; } = string.Empty;
        public string Secret { get; private set; } = string.Empty;
        public OAuthServerService Server => _services.GetRequiredService<OAuthServerService>();
        public IOAuthServerStore Store => _services.GetRequiredService<IOAuthServerStore>();
        public ISecurityAuditStore Audit => _services.GetRequiredService<ISecurityAuditStore>();
        public ILariAuthenticationService Authentication => _services.GetRequiredService<ILariAuthenticationService>();

        public static async Task<World> CreateAsync(
            bool enabled = true, bool secondFactor = true, IOAuthServerStore? store = null, IOAuthLinkNotifier? notifier = null)
        {
            var world = new World();
            var users = new InMemoryUserAccessStore();
            var sessions = new InMemoryAuthenticationSessionStore();
            var memberships = new InMemoryTenantMembershipStore();
            var codes = new InMemoryExternalSignInCodeStore();
            var audit = new InMemorySecurityAuditStore();
            var resolver = new StoreEffectiveAccessResolver(users, memberships);
            var authentication = new PasswordAuthenticationService(
                users, sessions, mfaChallenges: codes, encryption: new PlainEncryption(), auditStore: audit,
                memberships: memberships, accessResolver: resolver);

            var services = new ServiceCollection();
            services.AddSingleton<TimeProvider>(world.Clock);
            if (store is not null)
            {
                services.AddSingleton(store);
            }

            if (notifier is not null)
            {
                services.AddSingleton(notifier);
            }

            services.AddSingleton<IUserAccessStore>(users);
            services.AddSingleton<IExternalSignInCodeStore>(codes);
            services.AddSingleton<ISecurityAuditStore>(audit);
            services.AddSingleton<IEffectiveAccessResolver>(resolver);
            services.AddSingleton<ILariAuthenticationService>(authentication);
            services.AddSingleton(new LariLoginIdentifierLimiter(new LariRateLimitingOptions()));
            services.AddLariOAuthServer(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["OAuthServer:Enabled"] = enabled ? "true" : "false" })
                .Build());
            world._services = services.BuildServiceProvider();

            var profile = await authentication.RegisterAsync(
                new RegisterUserCommand(Tenant, Email, "Ana", Password, [], null, "ana"), Ct);
            world.UserId = profile.UserId;
            if (secondFactor)
            {
                var enrollment = await authentication.BeginMfaEnrollmentAsync(Tenant, profile.UserId, Ct);
                world._totpSecret = new Uri(enrollment.OtpAuthUri).Query.Split("secret=")[1].Split('&')[0];
                Assert.NotNull(await authentication.ConfirmMfaEnrollmentAsync(
                    Tenant, profile.UserId, Totp.ComputeCode(world._totpSecret, DateTimeOffset.UtcNow.AddSeconds(-30)), Ct));
            }

            var (client, secret) = await world.Server.CreateClientAsync(Tenant, "admin", Ct);
            await world.Server.SetRedirectUrisAsync(Tenant, "admin", [Redirect], Ct);
            (world.ClientId, world.Secret) = (client.ClientId, secret);
            return world;
        }

        public (string, string)[] Query(params (string Name, string Value)[] changes)
        {
            var challenge = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var query = new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["redirect_uri"] = Redirect,
                ["response_type"] = "code",
                ["scope"] = "home.voice",
                ["state"] = "state-1",
                ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256"
            };
            foreach (var (name, value) in changes)
            {
                query[name] = value;
            }

            return query.Select(pair => (pair.Key, pair.Value)).ToArray();
        }

        public AlexaOAuthController Controller((string, string)[]? query = null, (string, string)[]? form = null, string? cookie = null)
        {
            var context = new DefaultHttpContext { RequestServices = _services };
            if (query is not null)
            {
                context.Request.QueryString = QueryString.Create(query.Select(pair => new KeyValuePair<string, string?>(pair.Item1, pair.Item2)));
            }

            if (form is not null)
            {
                context.Request.ContentType = "application/x-www-form-urlencoded";
                context.Request.Form = new FormCollection(form.ToDictionary(pair => pair.Item1, pair => new StringValues(pair.Item2)));
            }

            if (cookie is not null)
            {
                context.Request.Headers.Cookie = $"{Cookie}={cookie}";
            }

            return new AlexaOAuthController { ControllerContext = new ControllerContext { HttpContext = context } };
        }

        public static string Transaction(ContentResult page)
            => Regex.Match(page.Content!, "name=\"transaction\" value=\"([^\"]+)\"").Groups[1].Value;

        public async Task<(string Transaction, string Cookie)> StartAsync()
        {
            var controller = Controller(query: Query());
            var page = Assert.IsType<ContentResult>(await controller.Authorize(Ct));
            var cookie = Regex.Match(controller.Response.Headers.SetCookie.ToString(), Cookie + "=([^;]+)").Groups[1].Value;
            return (Transaction(page), cookie);
        }

        public Task<IActionResult> PostAsync(string cookie, params (string, string)[] form)
            => Controller(form: form, cookie: cookie).Submit(Ct);

        public async Task<string> ReachConsentAsync(string transaction, string cookie)
        {
            var page = Assert.IsType<ContentResult>(await PostAsync(
                cookie, ("transaction", transaction), ("action", "signin"), ("identifier", Email), ("password", Password)));
            page = Assert.IsType<ContentResult>(await PostAsync(
                cookie, ("transaction", Transaction(page)), ("action", "code"), ("code", Totp.ComputeCode(_totpSecret!, DateTimeOffset.UtcNow))));
            return Transaction(page);
        }

        public async Task<string> AuthorizeAsync()
        {
            var (transaction, cookie) = await StartAsync();
            var consent = await ReachConsentAsync(transaction, cookie);
            var redirect = Assert.IsType<RedirectResult>(await PostAsync(cookie, ("transaction", consent), ("action", "approve")));
            Assert.StartsWith(Redirect + "?", redirect.Url, StringComparison.Ordinal);
            Assert.Contains("state=state-1", redirect.Url, StringComparison.Ordinal);
            return Regex.Match(redirect.Url, "[?&]code=([^&]+)").Groups[1].Value;
        }

        public (string, string)[] WithClient(params (string, string)[] fields)
            => [.. fields, ("client_id", ClientId), ("client_secret", Secret)];

        public Task<IActionResult> ExchangeAsync(string code, params (string Name, string Value)[] changes)
        {
            var fields = new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = Redirect,
                ["code_verifier"] = Verifier
            };
            foreach (var (name, value) in changes)
            {
                fields[name] = value;
            }

            return Controller(form: WithClient(fields.Select(pair => (pair.Key, pair.Value)).ToArray())).Token(Ct);
        }

        public Task<IActionResult> RefreshAsync(string refresh)
            => Controller(form: WithClient(("grant_type", "refresh_token"), ("refresh_token", refresh))).Token(Ct);

        public static (string Access, string Refresh) Tokens(IActionResult result)
        {
            var body = Assert.IsType<Dictionary<string, object>>(Assert.IsType<OkObjectResult>(result).Value);
            return ((string)body["access_token"], (string)body["refresh_token"]);
        }

        public async Task<(string Access, string Refresh)> LinkAsync() => Tokens(await ExchangeAsync(await AuthorizeAsync()));
    }
}
