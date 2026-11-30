using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiIdentityLifecycleJourneyTests
{
    private const string Password = "Valid-password-42!";

    [Fact]
    public async Task SelfRegistrationHonorsTenantPolicyAndLogoutRevokesIssuedSession()
    {
        await using var factory = new CoreApiFactory();
        using var client = factory.CreateClient();
        const string tenantId = "default";
        var cancellationToken = TestContext.Current.CancellationToken;

        var initialStatusResponse = await client.GetAsync(
            "/api/auth/status",
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, initialStatusResponse.StatusCode);
        using var initialStatus = JsonDocument.Parse(
            await initialStatusResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.True(initialStatus.RootElement.GetProperty("requiresBootstrap").GetBoolean());

        var registrationBeforeBootstrap = await RegisterSelfAsync(client, tenantId, "before-bootstrap");
        Assert.Equal(HttpStatusCode.Unauthorized, registrationBeforeBootstrap.StatusCode);

        var bootstrap = await client.PostAsJsonAsync(
            "/api/auth/bootstrap",
            new
            {
                tenantId,
                userName = "identity-admin",
                email = "identity-admin@example.test",
                displayName = "Identity Administrator",
                password = Password
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, bootstrap.StatusCode);

        var bootstrappedStatusResponse = await client.GetAsync(
            "/api/auth/status",
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, bootstrappedStatusResponse.StatusCode);
        using var bootstrappedStatus = JsonDocument.Parse(
            await bootstrappedStatusResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.False(bootstrappedStatus.RootElement.GetProperty("requiresBootstrap").GetBoolean());
        Assert.True(bootstrappedStatus.RootElement.GetProperty("registrationEnabled").GetBoolean());
        Assert.True(bootstrappedStatus.RootElement.GetProperty("passwordRegistrationEnabled").GetBoolean());

        var invalidRegistration = await RegisterSelfAsync(
            client,
            tenantId,
            "invalid-password-viewer",
            password: "short");
        Assert.Equal(HttpStatusCode.BadRequest, invalidRegistration.StatusCode);

        var settingsStore = factory.Services.GetRequiredService<ISystemSettingsStore>();
        var settings = await settingsStore.GetAsync(tenantId, cancellationToken);
        await settingsStore.UpsertAsync(
            settings with
            {
                SelfRegistrationEnabled = false,
                PasswordRegistrationEnabled = false,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedBy = "identity-lifecycle-test"
            },
            cancellationToken);

        var disabledStatusResponse = await client.GetAsync(
            "/api/auth/status",
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, disabledStatusResponse.StatusCode);
        using var disabledStatus = JsonDocument.Parse(
            await disabledStatusResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.False(disabledStatus.RootElement.GetProperty("registrationEnabled").GetBoolean());
        Assert.False(disabledStatus.RootElement.GetProperty("passwordRegistrationEnabled").GetBoolean());

        var disabledRegistration = await RegisterSelfAsync(client, tenantId, "disabled-registration");
        Assert.Equal(HttpStatusCode.Forbidden, disabledRegistration.StatusCode);

        await settingsStore.UpsertAsync(
            settings with
            {
                SelfRegistrationEnabled = true,
                PasswordRegistrationEnabled = true,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedBy = "identity-lifecycle-test"
            },
            cancellationToken);

        var enabledRegistration = await RegisterSelfAsync(client, tenantId, "self-registered-viewer");
        Assert.Equal(HttpStatusCode.OK, enabledRegistration.StatusCode);
        using var session = JsonDocument.Parse(
            await enabledRegistration.Content.ReadAsStringAsync(cancellationToken));
        Assert.False(session.RootElement.TryGetProperty("password", out _));
        Assert.False(session.RootElement.TryGetProperty("passwordHash", out _));
        var accessToken = session.RootElement.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(accessToken));

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        var profileResponse = await client.GetAsync("/api/auth/me", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, profileResponse.StatusCode);
        using var profile = JsonDocument.Parse(
            await profileResponse.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(
            "self-registered-viewer@example.test",
            profile.RootElement.GetProperty("email").GetString());
        Assert.Contains(
            profile.RootElement.GetProperty("roles").EnumerateArray()
                .Select(role => role.GetString()),
            role => role == LariRoles.Viewer);

        var logout = await client.PostAsync("/api/auth/logout", content: null, cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);

        var profileAfterLogout = await client.GetAsync("/api/auth/me", cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, profileAfterLogout.StatusCode);
    }

    [Fact]
    public async Task ProfileAdministrationAllowsTenantAdministratorAndRejectsViewer()
    {
        await using var factory = new CoreApiFactory();
        await using var administrator = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        var createViewer = await administrator.Client.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName = "identity-viewer",
                email = "identity-viewer@example.test",
                displayName = "Identity Viewer",
                password = Password,
                profileIds = new[] { BuiltInAccessProfiles.ViewerId }
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, createViewer.StatusCode);

        var profileList = await administrator.Client.GetAsync(
            "/api/auth/profiles",
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, profileList.StatusCode);
        using var profiles = JsonDocument.Parse(
            await profileList.Content.ReadAsStringAsync(cancellationToken));
        Assert.Equal(2, profiles.RootElement.GetArrayLength());
        Assert.Contains(
            profiles.RootElement.EnumerateArray()
                .Select(profile => profile.GetProperty("email").GetString()),
            email => email == "identity-viewer@example.test");

        using var viewer = factory.CreateClient();
        var login = await viewer.PostAsJsonAsync(
            "/api/auth/login",
            new
            {
                tenantId = administrator.TenantId,
                identifier = "identity-viewer",
                password = Password
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var session = JsonDocument.Parse(
            await login.Content.ReadAsStringAsync(cancellationToken));
        var accessToken = session.RootElement.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(accessToken));
        viewer.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", accessToken);

        var viewerProfileList = await viewer.GetAsync("/api/auth/profiles", cancellationToken);
        var viewerProfileCreate = await viewer.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName = "viewer-created-user",
                email = "viewer-created-user@example.test",
                displayName = "Unauthorized Profile",
                password = Password,
                profileIds = new[] { BuiltInAccessProfiles.ViewerId }
            },
            cancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, viewerProfileList.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, viewerProfileCreate.StatusCode);
    }

    private static Task<HttpResponseMessage> RegisterSelfAsync(
        HttpClient client,
        string tenantId,
        string userName,
        string password = Password)
        => client.PostAsJsonAsync(
            "/api/auth/register",
            new
            {
                tenantId,
                userName,
                email = $"{userName}@example.test",
                displayName = userName,
                password
            },
            TestContext.Current.CancellationToken);
}
