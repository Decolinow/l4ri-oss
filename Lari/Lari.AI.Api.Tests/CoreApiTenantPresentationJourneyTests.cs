using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiTenantPresentationJourneyTests
{
    private const string Password = "Valid-password-42!";

    [Fact]
    public async Task GetReturnsDefaultsForAnUnconfiguredTenant()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var response = await tenant.Client.GetAsync("/api/admin/presentation-settings", cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await ReadAsync(response, cancellationToken);
        Assert.Equal("en-US", body.RootElement.GetProperty("locale").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("currency").ValueKind);
        Assert.Equal("UTC", body.RootElement.GetProperty("timeZone").GetString());
    }

    [Fact]
    public async Task PutNormalisesPersistsAndExposesThePresentationSettings()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var put = await tenant.Client.PutAsJsonAsync(
            "/api/admin/presentation-settings",
            new { locale = "pt-br", currency = "brl", timeZone = "America/Sao_Paulo" },
            cancellationToken);

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using var saved = await ReadAsync(put, cancellationToken);
        Assert.Equal("pt-BR", saved.RootElement.GetProperty("locale").GetString());
        Assert.Equal("BRL", saved.RootElement.GetProperty("currency").GetString());
        Assert.Equal("America/Sao_Paulo", saved.RootElement.GetProperty("timeZone").GetString());

        using var get = await tenant.Client.GetAsync("/api/admin/presentation-settings", cancellationToken);
        using var loaded = await ReadAsync(get, cancellationToken);
        Assert.Equal("pt-BR", loaded.RootElement.GetProperty("locale").GetString());
        Assert.Equal("BRL", loaded.RootElement.GetProperty("currency").GetString());

        using var settings = await tenant.Client.GetAsync("/api/admin/settings", cancellationToken);
        using var settingsBody = await ReadAsync(settings, cancellationToken);
        var presentation = settingsBody.RootElement.GetProperty("presentation");
        Assert.Equal("pt-BR", presentation.GetProperty("locale").GetString());
        Assert.Equal("America/Sao_Paulo", presentation.GetProperty("timeZone").GetString());
    }

    [Fact]
    public async Task PutWithMissingFieldsFallsBackToDefaults()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var first = await tenant.Client.PutAsJsonAsync(
            "/api/admin/presentation-settings",
            new { locale = "fr-FR", currency = "EUR", timeZone = "Europe/Paris" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var reset = await tenant.Client.PutAsJsonAsync(
            "/api/admin/presentation-settings", new { }, cancellationToken);

        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        using var body = await ReadAsync(reset, cancellationToken);
        Assert.Equal("en-US", body.RootElement.GetProperty("locale").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("currency").ValueKind);
        Assert.Equal("UTC", body.RootElement.GetProperty("timeZone").GetString());
    }

    [Theory]
    [InlineData("not a locale", "USD", "UTC", "locale")]
    [InlineData("en-US", "ZZZ", "UTC", "currency")]
    [InlineData("en-US", "US", "UTC", "currency")]
    [InlineData("en-US", "USD", "Mars/Olympus_Mons", "time zone")]
    public async Task PutRejectsInvalidValuesWithProblemDetailsAndKeepsTheStoredValues(
        string locale,
        string currency,
        string timeZone,
        string expectedField)
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var valid = await tenant.Client.PutAsJsonAsync(
            "/api/admin/presentation-settings",
            new { locale = "pt-BR", currency = "BRL", timeZone = "America/Sao_Paulo" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);

        using var invalid = await tenant.Client.PutAsJsonAsync(
            "/api/admin/presentation-settings",
            new { locale, currency, timeZone },
            cancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("application/problem+json", invalid.Content.Headers.ContentType?.MediaType);
        using var problem = await ReadAsync(invalid, cancellationToken);
        Assert.Equal(400, problem.RootElement.GetProperty("status").GetInt32());
        var detail = problem.RootElement.GetProperty("detail").GetString();
        Assert.Contains(expectedField, detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(detail, problem.RootElement.GetProperty("message").GetString());

        using var stored = await tenant.Client.GetAsync("/api/admin/presentation-settings", cancellationToken);
        using var storedBody = await ReadAsync(stored, cancellationToken);
        Assert.Equal("pt-BR", storedBody.RootElement.GetProperty("locale").GetString());
    }

    [Fact]
    public async Task SettingsUpdateAcceptsPresentationAndOtherwiseKeepsIt()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var set = await tenant.Client.PutAsJsonAsync(
            "/api/admin/presentation-settings",
            new { locale = "pt-BR", currency = "BRL", timeZone = "America/Sao_Paulo" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);

        // An unrelated settings save must not reset the presentation settings.
        using var unrelated = await tenant.Client.PutAsJsonAsync(
            "/api/admin/settings",
            SettingsBody(presentation: null),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, unrelated.StatusCode);
        using var afterUnrelated = await tenant.Client.GetAsync("/api/admin/presentation-settings", cancellationToken);
        using var kept = await ReadAsync(afterUnrelated, cancellationToken);
        Assert.Equal("pt-BR", kept.RootElement.GetProperty("locale").GetString());

        using var changed = await tenant.Client.PutAsJsonAsync(
            "/api/admin/settings",
            SettingsBody(new { locale = "en-GB", currency = "GBP", timeZone = "Europe/London" }),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        using var afterChange = await tenant.Client.GetAsync("/api/admin/presentation-settings", cancellationToken);
        using var updated = await ReadAsync(afterChange, cancellationToken);
        Assert.Equal("en-GB", updated.RootElement.GetProperty("locale").GetString());
        Assert.Equal("GBP", updated.RootElement.GetProperty("currency").GetString());

        using var invalid = await tenant.Client.PutAsJsonAsync(
            "/api/admin/settings",
            SettingsBody(new { locale = "nope nope", currency = (string?)null, timeZone = (string?)null }),
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("application/problem+json", invalid.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task OnlyAdministratorsCanReadOrChangeThePresentationSettings()
    {
        await using var factory = new CoreApiFactory();
        await using var administrator = await CoreApiTestTenant.CreateAsync(factory);
        using var anonymous = factory.CreateClient();
        using var viewer = await CreateViewerAsync(factory, administrator);
        var cancellationToken = TestContext.Current.CancellationToken;
        var body = new { locale = "pt-BR", currency = "BRL", timeZone = "America/Sao_Paulo" };

        using var anonymousGet = await anonymous.GetAsync("/api/admin/presentation-settings", cancellationToken);
        using var anonymousPut = await anonymous.PutAsJsonAsync("/api/admin/presentation-settings", body, cancellationToken);
        using var viewerGet = await viewer.GetAsync("/api/admin/presentation-settings", cancellationToken);
        using var viewerPut = await viewer.PutAsJsonAsync("/api/admin/presentation-settings", body, cancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymousGet.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousPut.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerGet.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerPut.StatusCode);
    }

    [Fact]
    public async Task SignedInProfileCarriesTheEffectiveValuesForEveryClient()
    {
        await using var factory = new CoreApiFactory();
        await using var administrator = await CoreApiTestTenant.CreateAsync(factory);
        using var viewer = await CreateViewerAsync(factory, administrator);
        var cancellationToken = TestContext.Current.CancellationToken;

        // Defaults before anything is configured.
        using var defaultProfile = await viewer.GetAsync("/api/auth/me", cancellationToken);
        using var defaults = await ReadAsync(defaultProfile, cancellationToken);
        Assert.Equal("en-US", defaults.RootElement.GetProperty("locale").GetString());
        Assert.Equal(JsonValueKind.Null, defaults.RootElement.GetProperty("currency").ValueKind);
        Assert.Equal("UTC", defaults.RootElement.GetProperty("timeZone").GetString());

        using var put = await administrator.Client.PutAsJsonAsync(
            "/api/admin/presentation-settings",
            new { locale = "pt-BR", currency = "BRL", timeZone = "America/Sao_Paulo" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        // Existing fields stay in place; the new ones are additive.
        using var profileResponse = await viewer.GetAsync("/api/auth/me", cancellationToken);
        using var profile = await ReadAsync(profileResponse, cancellationToken);
        Assert.Equal(administrator.TenantId, profile.RootElement.GetProperty("tenantId").GetString());
        Assert.True(profile.RootElement.TryGetProperty("roles", out _));
        Assert.True(profile.RootElement.TryGetProperty("permissions", out _));
        Assert.Equal("pt-BR", profile.RootElement.GetProperty("locale").GetString());
        Assert.Equal("BRL", profile.RootElement.GetProperty("currency").GetString());
        Assert.Equal("America/Sao_Paulo", profile.RootElement.GetProperty("timeZone").GetString());

        // A fresh login returns the same values inside the session profile.
        using var anonymous = factory.CreateClient();
        using var login = await anonymous.PostAsJsonAsync(
            "/api/auth/login",
            new { tenantId = administrator.TenantId, identifier = administrator.UserName, password = Password },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var session = await ReadAsync(login, cancellationToken);
        var sessionProfile = session.RootElement.GetProperty("profile");
        Assert.Equal("pt-BR", sessionProfile.GetProperty("locale").GetString());
        Assert.Equal("BRL", sessionProfile.GetProperty("currency").GetString());
        Assert.Equal("America/Sao_Paulo", sessionProfile.GetProperty("timeZone").GetString());
    }

    [Fact]
    public async Task AuthStatusDescribesTheTenantPresentation()
    {
        await using var factory = new CoreApiFactory();
        await using var administrator = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        using var put = await administrator.Client.PutAsJsonAsync(
            "/api/admin/presentation-settings",
            new { locale = "pt-BR", currency = "BRL", timeZone = "America/Sao_Paulo" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using var anonymous = factory.CreateClient();
        using var response = await anonymous.GetAsync(
            $"/api/auth/status?tenantId={administrator.TenantId}", cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var status = await ReadAsync(response, cancellationToken);
        Assert.Equal("pt-BR", status.RootElement.GetProperty("locale").GetString());
        Assert.Equal("BRL", status.RootElement.GetProperty("currency").GetString());
        Assert.Equal("America/Sao_Paulo", status.RootElement.GetProperty("timeZone").GetString());
    }

    private static object SettingsBody(object? presentation) => new
    {
        selfRegistrationEnabled = true,
        passwordRegistrationEnabled = true,
        googleAuthenticationEnabled = false,
        gitHubAuthenticationEnabled = false,
        defaultProfileIds = new[] { "viewer" },
        presentation
    };

    private static async Task<JsonDocument> ReadAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));

    private static async Task<HttpClient> CreateViewerAsync(
        CoreApiFactory factory,
        CoreApiTestTenant administrator)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var userName = $"viewer-{Guid.NewGuid():N}"[..32];
        using var create = await administrator.Client.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName,
                email = $"{userName}@example.test",
                displayName = userName,
                password = Password,
                profileIds = new[] { BuiltInAccessProfiles.ViewerId }
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var client = factory.CreateClient();
        try
        {
            using var login = await client.PostAsJsonAsync(
                "/api/auth/login",
                new { tenantId = administrator.TenantId, identifier = userName, password = Password },
                cancellationToken);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            using var payload = await ReadAsync(login, cancellationToken);
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", payload.RootElement.GetProperty("accessToken").GetString());
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
