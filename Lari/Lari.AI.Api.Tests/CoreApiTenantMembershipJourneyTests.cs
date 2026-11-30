using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Xunit;

namespace Lari.AI.Api.Tests;

public sealed class CoreApiTenantMembershipJourneyTests
{
    private const string Password = "Valid-password-42!";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task TenantSwitchUsesTargetMembershipAndRejectsInactiveOrForeignTenants()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        await using var tenantB = await CoreApiTestTenant.CreateAdditionalAsync(factory, tenantA);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var tenantAProfileResponse = await tenantA.Client.GetAsync("/api/auth/me", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, tenantAProfileResponse.StatusCode);
        var tenantAProfile = await tenantAProfileResponse.Content.ReadFromJsonAsync<JsonElement>(
            JsonOptions,
            cancellationToken);
        var administratorUserId = tenantAProfile.GetProperty("userId").GetString();
        Assert.Equal(tenantA.TenantId, tenantAProfile.GetProperty("tenantId").GetString());
        Assert.False(string.IsNullOrWhiteSpace(administratorUserId));

        var suspendedTenantId = await CreateTenantAsync(tenantA.Client, "suspended-membership-target");
        var deletedTenantId = await CreateTenantAsync(tenantA.Client, "deleted-membership-target");
        using var suspendTenant = await tenantA.Client.PutAsJsonAsync(
            $"/api/admin/tenants/{suspendedTenantId}",
            new { status = "Suspended" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, suspendTenant.StatusCode);
        using var deleteTenant = await tenantA.Client.DeleteAsync(
            $"/api/admin/tenants/{deletedTenantId}",
            cancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteTenant.StatusCode);

        // The tenant keeps another active administrator, so demoting the shared one is allowed.
        using var secondAdministrator = await tenantB.Client.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName = "tenant-b-second-admin",
                email = "tenant-b-second-admin@example.test",
                displayName = "Tenant B Second Admin",
                password = Password,
                profileIds = new[] { BuiltInAccessProfiles.AdministratorId }
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, secondAdministrator.StatusCode);

        using var targetAccess = await tenantA.Client.PutAsJsonAsync(
            $"/api/admin/tenants/{tenantB.TenantId}/access/{administratorUserId}",
            new
            {
                profileIds = new[] { BuiltInAccessProfiles.ViewerId },
                permissions = Array.Empty<string>(),
                isActive = true
            },
            cancellationToken);
        Assert.True(targetAccess.StatusCode == HttpStatusCode.OK, await targetAccess.Content.ReadAsStringAsync(cancellationToken));

        using var createViewer = await tenantA.Client.PostAsJsonAsync(
            "/api/auth/profiles",
            new
            {
                userName = "tenant-a-only-viewer",
                email = "tenant-a-only-viewer@example.test",
                displayName = "Tenant A Only Viewer",
                password = Password,
                profileIds = new[] { BuiltInAccessProfiles.ViewerId }
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, createViewer.StatusCode);

        using var tenantListResponse = await tenantA.Client.GetAsync("/api/auth/tenants", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, tenantListResponse.StatusCode);
        var activeTenantList = await tenantListResponse.Content.ReadFromJsonAsync<JsonElement>(
            JsonOptions,
            cancellationToken);
        var activeTenants = activeTenantList.EnumerateArray().ToArray();
        Assert.Contains(activeTenants, tenant =>
            tenant.GetProperty("tenantId").GetString() == tenantA.TenantId);
        var tenantBMembership = Assert.Single(activeTenants, tenant =>
            tenant.GetProperty("tenantId").GetString() == tenantB.TenantId);
        Assert.Contains(
            tenantBMembership.GetProperty("roles").EnumerateArray().Select(role => role.GetString()),
            role => role == LariRoles.Viewer);
        Assert.DoesNotContain(
            tenantBMembership.GetProperty("permissions").EnumerateArray().Select(permission => permission.GetString()),
            permission => permission == LariPermissions.TenantsManage || permission == LariPermissions.PlatformView);
        Assert.DoesNotContain(activeTenants, tenant =>
            tenant.GetProperty("tenantId").GetString() == suspendedTenantId);
        Assert.DoesNotContain(activeTenants, tenant =>
            tenant.GetProperty("tenantId").GetString() == deletedTenantId);

        using var viewerClient = factory.CreateClient();
        using var viewerLogin = await viewerClient.PostAsJsonAsync(
            "/api/auth/login",
            new
            {
                tenantId = tenantA.TenantId,
                identifier = "tenant-a-only-viewer",
                password = Password
            },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, viewerLogin.StatusCode);
        var viewerSession = await viewerLogin.Content.ReadFromJsonAsync<SessionResult>(
            JsonOptions,
            cancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(viewerSession?.AccessToken));
        viewerClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", viewerSession!.AccessToken);

        var viewerTenants = await viewerClient.GetFromJsonAsync<JsonElement>(
            "/api/auth/tenants",
            JsonOptions,
            cancellationToken);
        Assert.Equal(
            new[] { tenantA.TenantId },
            viewerTenants.EnumerateArray()
                .Select(tenant => tenant.GetProperty("tenantId").GetString())
                .ToArray());
        using var foreignSwitch = await viewerClient.PostAsJsonAsync(
            "/api/auth/switch-tenant",
            new { tenantId = tenantB.TenantId },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, foreignSwitch.StatusCode);
        var viewerProfile = await viewerClient.GetFromJsonAsync<JsonElement>(
            "/api/auth/me",
            JsonOptions,
            cancellationToken);
        Assert.Equal(tenantA.TenantId, viewerProfile.GetProperty("tenantId").GetString());

        using var suspendedSwitch = await tenantA.Client.PostAsJsonAsync(
            "/api/auth/switch-tenant",
            new { tenantId = suspendedTenantId },
            cancellationToken);
        using var deletedSwitch = await tenantA.Client.PostAsJsonAsync(
            "/api/auth/switch-tenant",
            new { tenantId = deletedTenantId },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, suspendedSwitch.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, deletedSwitch.StatusCode);

        using var switchResponse = await tenantA.Client.PostAsJsonAsync(
            "/api/auth/switch-tenant",
            new { tenantId = tenantB.TenantId },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, switchResponse.StatusCode);
        var switchedSession = await switchResponse.Content.ReadFromJsonAsync<SessionResult>(
            JsonOptions,
            cancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(switchedSession?.AccessToken));
        using var tenantBClient = factory.CreateClient();
        tenantBClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", switchedSession!.AccessToken);

        var tenantBProfile = await tenantBClient.GetFromJsonAsync<JsonElement>(
            "/api/auth/me",
            JsonOptions,
            cancellationToken);
        Assert.Equal(administratorUserId, tenantBProfile.GetProperty("userId").GetString());
        Assert.Equal(tenantB.TenantId, tenantBProfile.GetProperty("tenantId").GetString());
        Assert.Contains(
            tenantBProfile.GetProperty("roles").EnumerateArray().Select(role => role.GetString()),
            role => role == LariRoles.Viewer);
        Assert.DoesNotContain(
            tenantBProfile.GetProperty("permissions").EnumerateArray().Select(permission => permission.GetString()),
            permission => permission == LariPermissions.TenantsManage || permission == LariPermissions.PlatformView);
        using var protectedProfileList = await tenantBClient.GetAsync(
            "/api/auth/profiles",
            cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, protectedProfileList.StatusCode);

        using var revokedTenantAProfile = await tenantA.Client.GetAsync("/api/auth/me", cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedTenantAProfile.StatusCode);
    }

    [Fact]
    public async Task SwitchToTheCurrentTenantIssuesASessionAndKeepsTheCurrentOneValid()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var switchResponse = await tenantA.Client.PostAsJsonAsync(
            "/api/auth/switch-tenant",
            new { tenantId = tenantA.TenantId },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, switchResponse.StatusCode);
        var issued = await switchResponse.Content.ReadFromJsonAsync<SessionResult>(
            JsonOptions,
            cancellationToken);
        Assert.False(string.IsNullOrWhiteSpace(issued?.AccessToken));

        // No tenant is left, so no session is revoked: the caller's own token and the new one both work.
        using var currentStillValid = await tenantA.Client.GetAsync("/api/auth/me", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, currentStillValid.StatusCode);
        using var issuedClient = factory.CreateClient();
        issuedClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", issued!.AccessToken);
        using var issuedProfile = await issuedClient.GetAsync("/api/auth/me", cancellationToken);
        Assert.Equal(HttpStatusCode.OK, issuedProfile.StatusCode);
    }

    [Fact]
    public async Task SingleTenantModeRejectsSwitchToAnotherActiveTenant()
    {
        await using var factory = new CoreApiFactory();
        await using var tenantA = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var tenantBId = $"single-mode-{Guid.NewGuid():N}";

        using var createTenant = await tenantA.Client.PostAsJsonAsync(
            "/api/admin/tenants",
            new { tenantId = tenantBId, displayName = "Single mode target" },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, createTenant.StatusCode);

        using var switchResponse = await tenantA.Client.PostAsJsonAsync(
            "/api/auth/switch-tenant",
            new { tenantId = tenantBId },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, switchResponse.StatusCode);

        var profile = await tenantA.Client.GetFromJsonAsync<JsonElement>(
            "/api/auth/me",
            JsonOptions,
            cancellationToken);
        Assert.Equal(tenantA.TenantId, profile.GetProperty("tenantId").GetString());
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

    private sealed record SessionResult(string AccessToken);
}
