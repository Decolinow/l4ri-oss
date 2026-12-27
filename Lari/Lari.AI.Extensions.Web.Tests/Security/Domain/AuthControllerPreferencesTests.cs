using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security.Domain;

/// <summary>GET/PUT /api/auth/me/preferences: status codes, the whitelist, per-user and per-tenant keys, the host without a store.</summary>
public sealed class AuthControllerPreferencesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AuthController Create(
        IUserPreferencesStore? store,
        string? userId = "user-1",
        string tenantId = "tenant-1",
        long? contentLength = null)
    {
        var claims = new List<Claim> { new(LariClaimTypes.TenantId, tenantId) };
        if (userId is not null) claims.Add(new Claim(ClaimTypes.NameIdentifier, userId));
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
        http.Request.ContentLength = contentLength;
        return new AuthController(
            new Mock<ILariAuthenticationService>().Object,
            new InMemoryUserAccessStore(),
            new InMemorySystemSettingsStore(),
            new ConfigurationBuilder().Build(),
            preferences: store)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static UpdatePreferencesRequest Request(params (string Key, string? Value)[] values)
        => new(values.ToDictionary(pair => pair.Key, pair => pair.Value));

    [Fact]
    public async Task Get_WhenNothingWasSaved_ReturnsAnEmptyDocument()
    {
        var result = await Create(new InMemoryUserPreferencesStore()).GetPreferences(Ct);

        var body = Assert.IsType<PreferencesResponse>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Empty(body.Preferences);
        Assert.Null(body.UpdatedAt);
    }

    [Fact]
    public async Task Put_ThenGet_RoundTripsForTheCaller()
    {
        var store = new InMemoryUserPreferencesStore();

        var put = await Create(store).PutPreferences(Request(("theme", "dark"), ("density", "compact")), Ct);
        var get = await Create(store).GetPreferences(Ct);

        var saved = Assert.IsType<PreferencesResponse>(Assert.IsType<OkObjectResult>(put).Value);
        Assert.NotNull(saved.UpdatedAt);
        var loaded = Assert.IsType<PreferencesResponse>(Assert.IsType<OkObjectResult>(get).Value);
        Assert.Equal("dark", loaded.Preferences["theme"]);
        Assert.Equal("compact", loaded.Preferences["density"]);
    }

    [Fact]
    public async Task Put_KeepsTheWhatsAppChoicesItDoesNotName()
    {
        var store = new InMemoryUserPreferencesStore();
        await Create(store).PutPreferences(Request(("theme", "dark"), ("whatsappNoticeDigest", "off")), Ct);

        await Create(store).PutPreferences(Request(("density", "compact")), Ct);

        var saved = (await store.GetAsync("tenant-1", "user-1", Ct))!.Values;
        Assert.Equal("off", saved["whatsappNoticeDigest"]);
        Assert.False(saved.ContainsKey("theme"));
    }

    [Fact]
    public async Task Put_IsKeyedByTheCallerAndTheirTenant()
    {
        var store = new InMemoryUserPreferencesStore();
        await Create(store, "user-1", "tenant-1").PutPreferences(Request(("theme", "dark")), Ct);

        var otherUser = await Create(store, "user-2", "tenant-1").GetPreferences(Ct);
        var otherTenant = await Create(store, "user-1", "tenant-2").GetPreferences(Ct);

        Assert.Empty(Assert.IsType<PreferencesResponse>(Assert.IsType<OkObjectResult>(otherUser).Value).Preferences);
        Assert.Empty(Assert.IsType<PreferencesResponse>(Assert.IsType<OkObjectResult>(otherTenant).Value).Preferences);
    }

    [Theory]
    [InlineData("theme", "purple")]
    [InlineData("password", "hunter2")]
    [InlineData("theme", null)]
    public async Task Put_RefusesWithBadRequestAndStoresNothing(string key, string? value)
    {
        var store = new InMemoryUserPreferencesStore();

        var result = await Create(store).PutPreferences(Request((key, value)), Ct);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(await store.GetAsync("tenant-1", "user-1", Ct));
    }

    [Fact]
    public async Task Put_WithoutADocument_ReturnsBadRequest()
    {
        var result = await Create(new InMemoryUserPreferencesStore()).PutPreferences(new UpdatePreferencesRequest(null), Ct);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Put_OverTheSizeLimit_Returns413()
    {
        var store = new InMemoryUserPreferencesStore();

        var result = await Create(store, contentLength: UserPreferencesPolicy.MaxDocumentBytes + 1)
            .PutPreferences(Request(("theme", "dark")), Ct);

        Assert.Equal(413, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Null(await store.GetAsync("tenant-1", "user-1", Ct));
    }

    [Fact]
    public async Task WithoutIdentity_ReturnsUnauthorized()
    {
        var controller = Create(new InMemoryUserPreferencesStore(), userId: null);

        Assert.IsType<UnauthorizedResult>(await controller.GetPreferences(Ct));
        Assert.IsType<UnauthorizedResult>(await controller.PutPreferences(Request(("theme", "dark")), Ct));
    }

    [Fact]
    public async Task HostWithoutAStore_Returns501()
    {
        var controller = Create(store: null);

        Assert.Equal(501, Assert.IsType<ObjectResult>(await controller.GetPreferences(Ct)).StatusCode);
        Assert.Equal(501, Assert.IsType<ObjectResult>(await controller.PutPreferences(Request(("theme", "dark")), Ct)).StatusCode);
    }
}
