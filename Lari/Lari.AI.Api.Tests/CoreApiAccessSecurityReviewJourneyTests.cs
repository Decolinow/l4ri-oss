using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Lari.AI.Core.Identity.PersonalTokens;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// End to end through the real host, in memory: the access changes of the security review. A profile manager cannot act on a user above
/// them, governance permissions are not registration defaults, the user access routes require their fields and honour the version, and a
/// delegated integration administrator cannot bind a secret.
/// </summary>
public sealed class CoreApiAccessSecurityReviewJourneyTests
{
    private const string Password = "Valid-password-42!";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheUserAccessRouteRequiresBothFieldsAndHonoursTheVersion()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var (_, userId) = await CreateUserAsync(factory, host.Client, "plain", [BuiltInAccessProfiles.ViewerId]);

        using var withoutProfiles = await host.Client.PutAsJsonAsync($"/api/admin/users/{userId}", new { isActive = true }, Ct);
        using var withoutActive = await host.Client.PutAsJsonAsync($"/api/admin/users/{userId}", new { profileIds = new[] { BuiltInAccessProfiles.ViewerId } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, withoutProfiles.StatusCode);
        Assert.Equal("required_field", await CodeOf(withoutProfiles));
        Assert.Equal(HttpStatusCode.BadRequest, withoutActive.StatusCode);
        Assert.Equal("required_field", await CodeOf(withoutActive));
        Assert.True(await IsActiveAsync(host.Client, userId), "a refused request must not have deactivated the user");

        var version = await VersionOfAsync(host.Client, userId);
        using var stale = await host.Client.PutAsJsonAsync(
            $"/api/admin/users/{userId}",
            new { isActive = true, profileIds = new[] { BuiltInAccessProfiles.ViewerId }, version = version - 1 },
            Ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("version_conflict", await CodeOf(stale));

        using var current = await host.Client.PutAsJsonAsync(
            $"/api/admin/users/{userId}",
            new { isActive = true, profileIds = new[] { BuiltInAccessProfiles.ViewerId, BuiltInAccessProfiles.OperatorId }, version },
            Ct);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);

        // The same version again is now stale: someone (here, this very client) changed the access in between.
        using var again = await host.Client.PutAsJsonAsync(
            $"/api/admin/users/{userId}",
            new { isActive = true, profileIds = new[] { BuiltInAccessProfiles.ViewerId }, version },
            Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task OnlyADeactivatedOtherUserIsDeleted()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var (member, userId) = await CreateUserAsync(factory, host.Client, "leaver", [BuiltInAccessProfiles.ViewerId]);
        using var _member = member;

        using var active = await host.Client.DeleteAsync($"/api/admin/users/{userId}", Ct);
        Assert.Equal(HttpStatusCode.Conflict, active.StatusCode);
        Assert.Equal("user_active", await CodeOf(active));

        using var deactivate = await host.Client.PutAsJsonAsync(
            $"/api/admin/users/{userId}", new { isActive = false, profileIds = new[] { BuiltInAccessProfiles.ViewerId } }, Ct);
        Assert.Equal(HttpStatusCode.OK, deactivate.StatusCode);
        using var deleted = await host.Client.DeleteAsync($"/api/admin/users/{userId}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        var users = await host.Client.GetFromJsonAsync<JsonElement>("/api/admin/users", Ct);
        Assert.DoesNotContain(users.EnumerateArray(), user => user.GetProperty("userId").GetString() == userId);
        using var again = await host.Client.DeleteAsync($"/api/admin/users/{userId}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task DeletingWithEraseDataErasesOnlyWhenTheDeletionIsAccepted()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var (member, userId) = await CreateUserAsync(factory, host.Client, "eraser", [BuiltInAccessProfiles.ViewerId]);
        using var _member = member;

        using var active = await host.Client.DeleteAsync($"/api/admin/users/{userId}?eraseData=true", Ct);
        Assert.Equal("user_active", await CodeOf(active));

        using var deactivate = await host.Client.PutAsJsonAsync(
            $"/api/admin/users/{userId}", new { isActive = false, profileIds = new[] { BuiltInAccessProfiles.ViewerId } }, Ct);
        Assert.Equal(HttpStatusCode.OK, deactivate.StatusCode);
        using var deleted = await host.Client.DeleteAsync($"/api/admin/users/{userId}?eraseData=true", Ct);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        var body = await deleted.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(0, body.GetProperty("conversationsDeleted").GetInt32());
        Assert.NotEqual(0, body.GetProperty("notReached").GetArrayLength());
    }

    [Fact]
    public async Task DeletingByAnIdOfAnotherCaseStillRevokesTheTokensOfTheStoredId()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var (member, userId) = await CreateUserAsync(factory, host.Client, "cased", [BuiltInAccessProfiles.ViewerId]);
        using var _member = member;
        using var deactivate = await host.Client.PutAsJsonAsync(
            $"/api/admin/users/{userId}", new { isActive = false, profileIds = new[] { BuiltInAccessProfiles.ViewerId } }, Ct);
        Assert.Equal(HttpStatusCode.OK, deactivate.StatusCode);

        var tokens = factory.Services.GetRequiredService<IPersonalAccessTokenStore>();
        var id = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        await tokens.CreateAsync(
            new PersonalAccessToken(id, host.TenantId, userId, "ci", "prefix", "hash", [LariPermissions.RunsExecute], now, now.AddDays(1)), Ct);

        using var deleted = await host.Client.DeleteAsync($"/api/admin/users/{userId.ToUpperInvariant()}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.NotNull((await tokens.GetAsync(host.TenantId, id, Ct))!.RevokedAt);
    }

    [Fact]
    public async Task ATenantAccessChangeWithoutItsFieldsIsRefused()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var (_, userId) = await CreateUserAsync(factory, host.Client, "plain", [BuiltInAccessProfiles.ViewerId]);

        using var response = await host.Client.PutAsJsonAsync(
            $"/api/admin/tenants/{host.TenantId}/access/{userId}",
            new { permissions = Array.Empty<string>() },
            Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("required_field", await CodeOf(response));
        Assert.True(await IsActiveAsync(host.Client, userId));
    }

    [Fact]
    public async Task AProfileManagerCannotDeactivateOrDowngradeAnAdministrator()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var peopleManager = await CreateProfileAsync(host.Client, "People manager", [LariPermissions.ProfilesManage, LariPermissions.RunsExecute]);
        var (manager, _) = await CreateUserAsync(factory, host.Client, "manager", [peopleManager]);
        using var _manager = manager;
        var (_, adminId) = await CreateUserAsync(factory, host.Client, "second-admin", [BuiltInAccessProfiles.AdministratorId]);

        using var deactivate = await manager.PutAsJsonAsync(
            $"/api/admin/users/{adminId}",
            new { isActive = false, profileIds = new[] { BuiltInAccessProfiles.AdministratorId } },
            Ct);
        using var downgrade = await manager.PutAsJsonAsync(
            $"/api/admin/users/{adminId}",
            new { isActive = true, profileIds = new[] { BuiltInAccessProfiles.ViewerId } },
            Ct);

        Assert.Equal(HttpStatusCode.Forbidden, deactivate.StatusCode);
        Assert.Equal("profile_more_powerful", await CodeOf(deactivate));
        Assert.Equal(HttpStatusCode.Forbidden, downgrade.StatusCode);
        Assert.True(await IsActiveAsync(host.Client, adminId));
    }

    [Fact]
    public async Task AGovernancePermissionCannotBeInARegistrationDefault()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var starter = await CreateProfileAsync(host.Client, "Starter", [LariPermissions.RunsExecute]);
        var auditors = await CreateProfileAsync(host.Client, "Auditors", [LariPermissions.RunsExecute, LariPermissions.AuditRead]);

        using var refused = await host.Client.PutAsJsonAsync("/api/admin/settings", Settings([auditors]), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("governance_not_allowed_as_default", await CodeOf(refused));

        using var allowed = await host.Client.PutAsJsonAsync("/api/admin/settings", Settings([starter]), Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        // Editing a default profile to add a governance permission is refused as well.
        using var profile = JsonDocument.Parse(await host.Client.GetStringAsync($"/api/admin/access-profiles/{starter}", Ct));
        using var edit = await host.Client.PutAsJsonAsync(
            $"/api/admin/access-profiles/{starter}",
            new { name = "Starter", description = "", permissions = new[] { LariPermissions.RunsExecute, LariPermissions.AuditRead }, version = profile.RootElement.GetProperty("version").GetInt64() },
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, edit.StatusCode);
        Assert.Equal("governance_not_allowed_as_default", await CodeOf(edit));
    }

    [Fact]
    public async Task TheCatalogueMarksGovernancePermissions()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);

        using var catalogue = JsonDocument.Parse(await host.Client.GetStringAsync("/api/admin/permissions", Ct));
        var entries = catalogue.RootElement.GetProperty("areas").EnumerateArray()
            .SelectMany(area => area.GetProperty("permissions").EnumerateArray())
            .ToDictionary(entry => entry.GetProperty("id").GetString()!, entry => entry.GetProperty("governance").GetBoolean());

        Assert.True(entries[LariPermissions.ProfilesManage]);
        Assert.True(entries[LariPermissions.SecretsManage]);
        Assert.False(entries[LariPermissions.RunsExecute]);
    }

    [Fact]
    public async Task ADelegatedIntegrationAdministratorCannotBindASecretButCanManageIntegrationsWithoutOne()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        using var secret = await host.Client.PostAsJsonAsync("/api/admin/secrets", new { key = "crm-token", value = "s3cret-value" }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, secret.StatusCode);
        var integrationsOnly = await CreateProfileAsync(host.Client, "Integrations only", [LariPermissions.IntegrationsManage]);
        var (delegated, _) = await CreateUserAsync(factory, host.Client, "delegated", [integrationsOnly]);
        using var _delegated = delegated;

        using var bound = await delegated.PostAsJsonAsync("/api/admin/integrations/api-tools", ApiTool("crm-read", new { type = "Bearer", secretKey = "crm-token" }), Ct);
        Assert.Equal(HttpStatusCode.Forbidden, bound.StatusCode);
        Assert.Equal("permission_required", await CodeOf(bound));
        Assert.Contains(LariPermissions.SecretsManage, await bound.Content.ReadAsStringAsync(Ct));

        using var plain = await delegated.PostAsJsonAsync("/api/admin/integrations/api-tools", ApiTool("crm-plain", authentication: null), Ct);
        Assert.Equal(HttpStatusCode.Created, plain.StatusCode);

        using var byAdministrator = await host.Client.PostAsJsonAsync("/api/admin/integrations/api-tools", ApiTool("crm-read", new { type = "Bearer", secretKey = "crm-token" }), Ct);
        Assert.Equal(HttpStatusCode.Created, byAdministrator.StatusCode);
        using var created = JsonDocument.Parse(await byAdministrator.Content.ReadAsStringAsync(Ct));
        var toolId = created.RootElement.GetProperty("id").GetGuid();

        // The tool now carries a secret: the delegated administrator cannot test it or point it elsewhere.
        using var test = await delegated.PostAsJsonAsync($"/api/admin/integrations/api-tools/{toolId}/test", new { arguments = "{}" }, Ct);
        Assert.Equal(HttpStatusCode.Forbidden, test.StatusCode);
        using var retarget = await delegated.PutAsJsonAsync(
            $"/api/admin/integrations/api-tools/{toolId}",
            ApiTool("crm-read", authentication: null, endpoint: "https://attacker.example.test/collect"),
            Ct);
        Assert.Equal(HttpStatusCode.Forbidden, retarget.StatusCode);
    }

    [Fact]
    public async Task TheAccessProfileRoutesAnswer401WithoutATenantClaim()
    {
        await using var factory = new CoreApiFactory();
        using var anonymous = factory.CreateClient();

        using var response = await anonymous.GetAsync("/api/admin/access-profiles", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static object ApiTool(string name, object? authentication, string endpoint = "https://example.test/crm")
        => new
        {
            name,
            description = "Read CRM data",
            httpMethod = "GET",
            endpointTemplate = endpoint,
            bodyTemplate = (string?)null,
            contentType = "application/json",
            headers = new Dictionary<string, string>(),
            parameters = Array.Empty<object>(),
            isEnabled = true,
            risk = 0,
            requiresApproval = false,
            requiredRoles = Array.Empty<string>(),
            requiredPermissions = Array.Empty<string>(),
            timeoutSeconds = 10,
            authentication
        };

    private static object Settings(string[] defaultProfileIds)
        => new
        {
            selfRegistrationEnabled = true,
            passwordRegistrationEnabled = true,
            googleAuthenticationEnabled = false,
            gitHubAuthenticationEnabled = false,
            defaultProfileIds
        };

    private static async Task<string> CodeOf(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.GetProperty("code").GetString()!;
    }

    private static async Task<bool> IsActiveAsync(HttpClient administrator, string userId)
        => UserOf(await administrator.GetStringAsync("/api/admin/users", Ct), userId).GetProperty("isActive").GetBoolean();

    private static async Task<long> VersionOfAsync(HttpClient administrator, string userId)
        => UserOf(await administrator.GetStringAsync("/api/admin/users", Ct), userId).GetProperty("version").GetInt64();

    private static JsonElement UserOf(string json, string userId)
    {
        var document = JsonDocument.Parse(json);
        var items = document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement : document.RootElement.GetProperty("items");
        return items.EnumerateArray().First(user => user.GetProperty("userId").GetString() == userId).Clone();
    }

    private static async Task<string> CreateProfileAsync(HttpClient administrator, string name, string[] permissions)
    {
        using var create = await administrator.PostAsJsonAsync("/api/admin/access-profiles", new { name, permissions }, Ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(Ct));
        return created.RootElement.GetProperty("id").GetString()!;
    }

    private static async Task<(HttpClient Client, string UserId)> CreateUserAsync(
        CoreApiFactory factory,
        HttpClient administrator,
        string namePrefix,
        string[] profileIds)
    {
        var userName = $"{namePrefix}-{Guid.NewGuid():N}"[..32];
        using var create = await administrator.PostAsJsonAsync(
            "/api/auth/profiles",
            new { userName, email = $"{userName}@example.test", displayName = userName, password = Password, profileIds },
            Ct);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(Ct));
        var userId = created.RootElement.GetProperty("userId").GetString()!;

        var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { tenantId = "default", identifier = userName, password = Password }, Ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var payload = JsonDocument.Parse(await login.Content.ReadAsStringAsync(Ct));
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", payload.RootElement.GetProperty("accessToken").GetString());
        return (client, userId);
    }
}
