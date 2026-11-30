using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>GET/PUT /api/auth/me/preferences through the real community host: round trip, validation, isolation.</summary>
public sealed class CoreApiUserPreferencesJourneyTests
{
    private const string Password = "Valid-password-42!";
    private const string Route = "/api/auth/me/preferences";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Get_BeforeAnythingIsSaved_ReturnsAnEmptyDocument()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        using var response = await tenant.Client.GetAsync(Route, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await ReadAsync(response);
        Assert.Empty(body.RootElement.GetProperty("preferences").EnumerateObject());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("updatedAt").ValueKind);
    }

    [Fact]
    public async Task Put_ThenGet_RoundTripsAndTheNextPutReplacesTheDocument()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        using var first = await tenant.Client.PutAsJsonAsync(
            Route,
            new { preferences = new { theme = "dark", density = "compact", locale = "pt-BR", timeZone = "browser" } },
            Ct);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var saved = await ReadAsync(first);
        Assert.Equal("dark", saved.RootElement.GetProperty("preferences").GetProperty("theme").GetString());
        Assert.NotEqual(JsonValueKind.Null, saved.RootElement.GetProperty("updatedAt").ValueKind);

        using var loaded = await ReadAsync(await tenant.Client.GetAsync(Route, Ct));
        var preferences = loaded.RootElement.GetProperty("preferences");
        Assert.Equal("compact", preferences.GetProperty("density").GetString());
        Assert.Equal("pt-BR", preferences.GetProperty("locale").GetString());

        using var second = await tenant.Client.PutAsJsonAsync(Route, new { preferences = new { sendMode = "modifier" } }, Ct);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var replaced = await ReadAsync(await tenant.Client.GetAsync(Route, Ct));
        var properties = replaced.RootElement.GetProperty("preferences").EnumerateObject().ToArray();
        Assert.Single(properties);
        Assert.Equal("sendMode", properties[0].Name);
    }

    [Theory]
    [InlineData("""{"preferences":{"theme":"purple"}}""")]
    [InlineData("""{"preferences":{"favouriteColour":"red"}}""")]
    [InlineData("""{"preferences":{"password":"hunter2"}}""")]
    [InlineData("""{"preferences":{"theme":null}}""")]
    [InlineData("""{"preferences":{"density":"compact","locale":"xx-XX"}}""")]
    [InlineData("""{}""")]
    public async Task Put_RefusesUnknownKeysAndInvalidValuesAndKeepsTheStoredDocument(string json)
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        using var valid = await tenant.Client.PutAsJsonAsync(Route, new { preferences = new { theme = "light" } }, Ct);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);

        using var response = await tenant.Client.PutAsync(Route, Json(json), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var stored = await ReadAsync(await tenant.Client.GetAsync(Route, Ct));
        Assert.Equal("light", stored.RootElement.GetProperty("preferences").GetProperty("theme").GetString());
    }

    [Fact]
    public async Task Put_RefusesAnOversizedBody()
    {
        await using var factory = new CoreApiFactory();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        var oversized = "{\"preferences\":{\"theme\":\"" + new string('x', 5000) + "\"}}";
        using var response = await tenant.Client.PutAsync(Route, Json(oversized), Ct);

        Assert.True(
            response.StatusCode is HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.BadRequest,
            $"Unexpected status {(int)response.StatusCode}.");
    }

    [Fact]
    public async Task Routes_RequireAuthentication()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Route, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync(Route, new { preferences = new { theme = "dark" } }, Ct)).StatusCode);
    }

    [Fact]
    public async Task TwoUsersOfTheSameTenantDoNotSeeEachOthersPreferences()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        using var other = await RegisterAndSignInAsync(factory, admin);

        using var put = await admin.Client.PutAsJsonAsync(Route, new { preferences = new { theme = "dark" } }, Ct);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using var otherView = await ReadAsync(await other.GetAsync(Route, Ct));
        Assert.Empty(otherView.RootElement.GetProperty("preferences").EnumerateObject());

        using var otherPut = await other.PutAsJsonAsync(Route, new { preferences = new { theme = "light" } }, Ct);
        Assert.Equal(HttpStatusCode.OK, otherPut.StatusCode);
        using var adminView = await ReadAsync(await admin.Client.GetAsync(Route, Ct));
        Assert.Equal("dark", adminView.RootElement.GetProperty("preferences").GetProperty("theme").GetString());
    }

    [Fact]
    public async Task TheSameUserHasOneDocumentPerTenant()
    {
        await using var factory = new CoreApiFactory();
        await using var first = await CoreApiTestTenant.CreateAsync(factory);
        await using var second = await CoreApiTestTenant.CreateAdditionalAsync(factory, first);

        using var put = await first.Client.PutAsJsonAsync(Route, new { preferences = new { density = "compact" } }, Ct);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using var otherTenantView = await ReadAsync(await second.Client.GetAsync(Route, Ct));
        Assert.Empty(otherTenantView.RootElement.GetProperty("preferences").EnumerateObject());
    }

    private static async Task<HttpClient> RegisterAndSignInAsync(CoreApiFactory factory, CoreApiTestTenant admin)
    {
        var userName = Guid.NewGuid().ToString("N")[..24];
        using var register = await admin.Client.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName,
                email = $"{userName}@example.test",
                displayName = userName,
                password = Password,
                profileIds = Array.Empty<string>()
            },
            Ct);
        register.EnsureSuccessStatusCode();

        var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { tenantId = admin.TenantId, identifier = userName, password = Password },
            Ct);
        login.EnsureSuccessStatusCode();
        using var body = await ReadAsync(login);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.RootElement.GetProperty("accessToken").GetString());
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
}
