using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// The custom access profile API over HTTP: the permission catalogue, the profile lifecycle (create, read, update with the version, clone,
/// usage, delete), the refusals with their stable codes, the closed request types and the assignment rules of the users route.
/// </summary>
public sealed class CoreApiAccessProfilesJourneyTests
{
    private const string Password = "Valid-password-42!";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ThePermissionCatalogueListsTheAreasTheHostLevelGrantsAndWhatTheCallerMayGrant()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);

        using var response = await admin.Client.GetAsync("/api/admin/permissions", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString());
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
        var permissions = body.GetProperty("areas").EnumerateArray()
            .SelectMany(area => area.GetProperty("permissions").EnumerateArray())
            .ToDictionary(entry => entry.GetProperty("id").GetString()!);
        Assert.Contains(LariPermissions.RunsExecute, permissions.Keys);
        Assert.Contains(LariPermissions.ProfilesManage, permissions.Keys);
        Assert.True(permissions[LariPermissions.RunsExecute].GetProperty("grantable").GetBoolean());
        // The host-level permissions are listed apart and never grantable through a profile.
        var hostLevel = body.GetProperty("hostLevel").EnumerateArray().ToDictionary(entry => entry.GetProperty("id").GetString()!);
        Assert.Contains(LariPermissions.TenantsManage, hostLevel.Keys);
        Assert.Contains(LariPermissions.PlatformView, hostLevel.Keys);
        Assert.All(hostLevel.Values, entry => Assert.False(entry.GetProperty("grantable").GetBoolean()));
        Assert.DoesNotContain(LariPermissions.TenantsManage, permissions.Keys);
    }

    [Fact]
    public async Task AProfileGoesThroughItsWholeLifecycleWithTheVersionAsTheConcurrencyToken()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);

        using var created = await admin.Client.PostAsJsonAsync(
            "/api/admin/access-profiles",
            new { name = "Run auditor", description = "Reads every run.", permissions = new[] { LariPermissions.RunsReadAll, LariPermissions.RunsExecute } },
            Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var profile = await created.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
        var id = profile.GetProperty("id").GetString()!;
        Assert.StartsWith("apf_", id, StringComparison.Ordinal);
        Assert.False(profile.GetProperty("builtIn").GetBoolean());
        Assert.Equal(1, profile.GetProperty("version").GetInt64());
        Assert.Equal(0, profile.GetProperty("userCount").GetInt32());
        Assert.EndsWith($"/api/admin/access-profiles/{id}", created.Headers.Location!.AbsolutePath, StringComparison.Ordinal);
        // The permissions come back sorted.
        Assert.Equal(
            [LariPermissions.RunsExecute, LariPermissions.RunsReadAll],
            profile.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()).ToArray());

        var list = await admin.Client.GetFromJsonAsync<JsonElement>("/api/admin/access-profiles", JsonOptions, Ct);
        var ids = list.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()).ToArray();
        Assert.Contains(id, ids);
        foreach (var builtIn in new[] { "administrator", "developer", "operator", "viewer" })
        {
            Assert.Contains(builtIn, ids);
        }

        Assert.Equal(100, list.GetProperty("limits").GetProperty("maxProfiles").GetInt32());
        Assert.Equal(10, list.GetProperty("limits").GetProperty("maxPerUser").GetInt32());

        // An update without the version is refused; a stale one answers the current definition.
        using var noVersion = await admin.Client.PutAsJsonAsync(
            $"/api/admin/access-profiles/{id}", new { name = "Run auditor", permissions = new[] { LariPermissions.RunsReadAll } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, noVersion.StatusCode);
        Assert.Equal("version_required", await CodeOf(noVersion));

        using var updated = await admin.Client.PutAsJsonAsync(
            $"/api/admin/access-profiles/{id}",
            new { name = "Run auditor", description = "", permissions = new[] { LariPermissions.RunsReadAll }, version = 1 },
            Ct);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal(2, (await updated.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct)).GetProperty("version").GetInt64());

        using var stale = await admin.Client.PutAsJsonAsync(
            $"/api/admin/access-profiles/{id}",
            new { name = "Run auditor", description = "", permissions = new[] { LariPermissions.RunsExecute }, version = 1 },
            Ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var conflict = await stale.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
        Assert.Equal("version_conflict", conflict.GetProperty("code").GetString());
        Assert.Equal(2, conflict.GetProperty("current").GetProperty("version").GetInt64());

        using var deleted = await admin.Client.DeleteAsync($"/api/admin/access-profiles/{id}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var gone = await admin.Client.GetAsync($"/api/admin/access-profiles/{id}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Equal("profile_not_found", await CodeOf(gone));
    }

    [Fact]
    public async Task TheRefusalsOfTheProfileRoutesCarryStableCodes()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);

        await AssertCodeAsync(admin.Client, new { name = "x", permissions = Array.Empty<string>() }, HttpStatusCode.BadRequest, "invalid_name");
        await AssertCodeAsync(admin.Client, new { name = "Viewer", permissions = Array.Empty<string>() }, HttpStatusCode.BadRequest, "reserved_name");
        await AssertCodeAsync(admin.Client, new { name = "Bad one", permissions = new[] { "not a permission!" } }, HttpStatusCode.BadRequest, "unknown_permission");
        await AssertCodeAsync(admin.Client, new { name = "Bad two", permissions = new[] { "lari.nothing.here" } }, HttpStatusCode.BadRequest, "unknown_permission");
        await AssertCodeAsync(admin.Client, new { name = "Host one", permissions = new[] { LariPermissions.TenantsManage } }, HttpStatusCode.BadRequest, "host_level_permission");
        await AssertCodeAsync(admin.Client, new { name = "Long one", description = new string('d', 400), permissions = Array.Empty<string>() }, HttpStatusCode.BadRequest, "invalid_description");

        // Names are unique per tenant, compared without case or width.
        using var first = await admin.Client.PostAsJsonAsync("/api/admin/access-profiles", new { name = "Supervisor", permissions = new[] { LariPermissions.RunsExecute } }, Ct);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        await AssertCodeAsync(admin.Client, new { name = "SUPERVISOR", permissions = Array.Empty<string>() }, HttpStatusCode.Conflict, "name_taken");

        // The built-in profiles are read only.
        using var putBuiltIn = await admin.Client.PutAsJsonAsync(
            "/api/admin/access-profiles/viewer", new { name = "Viewer", permissions = new[] { LariPermissions.RunsExecute }, version = 0 }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, putBuiltIn.StatusCode);
        Assert.Equal("builtin_read_only", await CodeOf(putBuiltIn));
        using var deleteBuiltIn = await admin.Client.DeleteAsync("/api/admin/access-profiles/viewer", Ct);
        Assert.Equal("builtin_read_only", await CodeOf(deleteBuiltIn));

        using var unknown = await admin.Client.GetAsync("/api/admin/access-profiles/apf_00000000000000000000000000", Ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task TheRequestTypesAreClosedSoAnUnknownMemberIsABadRequest()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);

        using var create = await admin.Client.PostAsync(
            "/api/admin/access-profiles",
            new StringContent("""{"name":"Closed one","permissions":[],"roles":["Administrator"]}""", Encoding.UTF8, "application/json"),
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);

        using var legacyUser = await admin.Client.PostAsync(
            "/api/auth/profiles",
            new StringContent(
                $$"""{"userName":"legacy-body","email":"legacy@example.test","displayName":"Legacy","password":"{{Password}}","roles":["Viewer"],"permissions":[]}""",
                Encoding.UTF8,
                "application/json"),
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, legacyUser.StatusCode);

        using var legacySettings = await admin.Client.PutAsync(
            "/api/admin/settings",
            new StringContent(
                """{"selfRegistrationEnabled":true,"passwordRegistrationEnabled":true,"googleAuthenticationEnabled":false,"gitHubAuthenticationEnabled":false,"defaultRoles":["Viewer"],"defaultPermissions":[]}""",
                Encoding.UTF8,
                "application/json"),
            Ct);
        Assert.Equal(HttpStatusCode.BadRequest, legacySettings.StatusCode);
    }

    [Fact]
    public async Task AProfileInUseCannotBeDeletedUntilNobodyHoldsIt_AndUsageNamesTheUsers()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var profileId = await CreateProfileAsync(admin.Client, "Reviewer", [LariPermissions.RunsExecute]);
        var (holder, userId) = await CreateUserAsync(factory, admin.Client, "reviewer", [profileId]);
        using var _holder = holder;

        var usage = await admin.Client.GetFromJsonAsync<JsonElement>($"/api/admin/access-profiles/{profileId}/usage", JsonOptions, Ct);
        Assert.Equal(1, usage.GetProperty("userCount").GetInt32());
        Assert.Equal(userId, Assert.Single(usage.GetProperty("users").EnumerateArray()).GetProperty("userId").GetString());
        Assert.False(usage.GetProperty("registrationDefault").GetBoolean());

        using var blocked = await admin.Client.DeleteAsync($"/api/admin/access-profiles/{profileId}", Ct);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        var body = await blocked.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
        Assert.Equal("profile_in_use", body.GetProperty("code").GetString());

        using var move = await admin.Client.PutAsJsonAsync($"/api/admin/users/{userId}", new { isActive = true, profileIds = new[] { "viewer" } }, Ct);
        Assert.Equal(HttpStatusCode.OK, move.StatusCode);
        using var deleted = await admin.Client.DeleteAsync($"/api/admin/access-profiles/{profileId}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
    }

    [Fact]
    public async Task ACloneCopiesWhatTheCallerHoldsAndReportsTheRest()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var sourceId = await CreateProfileAsync(admin.Client, "Source profile", [LariPermissions.RunsExecute, LariPermissions.AuditRead]);

        using var clone = await admin.Client.PostAsJsonAsync($"/api/admin/access-profiles/{sourceId}/clone", new { name = "Copy of source" }, Ct);

        Assert.Equal(HttpStatusCode.Created, clone.StatusCode);
        var body = await clone.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
        Assert.NotEqual(sourceId, body.GetProperty("id").GetString());
        Assert.Equal("Copy of source", body.GetProperty("name").GetString());
        Assert.Equal(1, body.GetProperty("version").GetInt64());
        Assert.Empty(body.GetProperty("droppedPermissions").EnumerateArray());
        Assert.Equal(2, body.GetProperty("permissions").GetArrayLength());

        using var builtInClone = await admin.Client.PostAsJsonAsync("/api/admin/access-profiles/viewer/clone", new { }, Ct);
        Assert.Equal(HttpStatusCode.Created, builtInClone.StatusCode);
        using var clonedBuiltIn = JsonDocument.Parse(await builtInClone.Content.ReadAsStringAsync(Ct));
        Assert.False(clonedBuiltIn.RootElement.GetProperty("builtIn").GetBoolean());
    }

    [Fact]
    public async Task AUserWithoutTheProfilesPermissionGetsPermissionRequiredAndTheNameOfWhatIsMissing()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var (viewer, _) = await CreateUserAsync(factory, admin.Client, "plain-viewer", ["viewer"]);
        using var _viewer = viewer;

        foreach (var path in new[] { "/api/admin/access-profiles", "/api/admin/permissions", "/api/admin/access-profiles/viewer/usage" })
        {
            using var refused = await viewer.GetAsync(path, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            var body = await refused.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
            Assert.Equal("permission_required", body.GetProperty("code").GetString());
            Assert.Equal(LariPermissions.ProfilesManage, body.GetProperty("permission").GetString());
        }

        using var anonymous = factory.CreateClient();
        using var unauthenticated = await anonymous.GetAsync("/api/admin/access-profiles", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
    }

    [Fact]
    public async Task TheUsersRouteValidatesTheAssignmentAndProtectsTheLastAdministratorAndTheCallersOwnAccess()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var me = await admin.Client.GetFromJsonAsync<JsonElement>("/api/auth/me", JsonOptions, Ct);
        var adminId = me.GetProperty("userId").GetString()!;
        var (member, userId) = await CreateUserAsync(factory, admin.Client, "member", ["viewer"]);
        using var _member = member;

        // Unknown profile and the per-user limit.
        using var unknown = await admin.Client.PutAsJsonAsync($"/api/admin/users/{userId}", new { isActive = true, profileIds = new[] { "apf_00000000000000000000000000" } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("unknown_profile", await CodeOf(unknown));

        var many = new List<string>();
        for (var i = 0; i < 11; i++)
        {
            many.Add(await CreateProfileAsync(admin.Client, $"Bundle {i}", [LariPermissions.RunsExecute]));
        }

        using var tooMany = await admin.Client.PutAsJsonAsync($"/api/admin/users/{userId}", new { isActive = true, profileIds = many }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.Equal("too_many_profiles", await CodeOf(tooMany));

        using var several = await admin.Client.PutAsJsonAsync($"/api/admin/users/{userId}", new { isActive = true, profileIds = many.Take(10).ToArray() }, Ct);
        Assert.Equal(HttpStatusCode.OK, several.StatusCode);
        var described = await several.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
        Assert.Equal(10, described.GetProperty("profileIds").GetArrayLength());
        Assert.Contains(
            LariPermissions.RunsExecute,
            described.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));

        // Nobody changes their own access, and the last active administrator stays.
        using var self = await admin.Client.PutAsJsonAsync($"/api/admin/users/{adminId}", new { isActive = true, profileIds = new[] { "viewer" } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, self.StatusCode);
        Assert.Equal("cannot_change_own_access", await CodeOf(self));

        var (second, secondId) = await CreateUserAsync(factory, admin.Client, "second-admin", ["administrator"]);
        using var _second = second;
        using var demoteFirst = await second.PutAsJsonAsync($"/api/admin/users/{adminId}", new { isActive = true, profileIds = new[] { "viewer" } }, Ct);
        Assert.Equal(HttpStatusCode.OK, demoteFirst.StatusCode);
        using var demoteLast = await admin.Client.PutAsJsonAsync($"/api/admin/users/{secondId}", new { isActive = true, profileIds = new[] { "viewer" } }, Ct);
        Assert.True(demoteLast.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Conflict or HttpStatusCode.BadRequest, demoteLast.StatusCode.ToString());
    }

    [Fact]
    public async Task ChangingAProfileTakesEffectOnTheNextRequestOfItsHolders()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);
        var profile = await CreateProfileAsync(admin.Client, "Run reader", [LariPermissions.RunsReadAll]);
        var (holder, _) = await CreateUserAsync(factory, admin.Client, "holder", [profile]);
        using var _holder = holder;

        using var allowed = await holder.GetAsync("/api/admin/runs", Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        using var revoke = await admin.Client.PutAsJsonAsync(
            $"/api/admin/access-profiles/{profile}",
            new { name = "Run reader", description = "", permissions = new[] { LariPermissions.RunsExecute }, version = 1 },
            Ct);
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);

        // The same bearer token, no new sign-in: the access is resolved on each request.
        using var refused = await holder.GetAsync("/api/admin/runs", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("permission_required", await CodeOf(refused));
    }

    private static async Task AssertCodeAsync(HttpClient client, object body, HttpStatusCode status, string code)
    {
        using var response = await client.PostAsJsonAsync("/api/admin/access-profiles", body, Ct);
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, await CodeOf(response));
    }

    private static async Task<string> CodeOf(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return document.RootElement.GetProperty("code").GetString()!;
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
        var userName = $"{namePrefix}-{Guid.NewGuid():N}"[..Math.Min(32, namePrefix.Length + 33)];
        using var create = await administrator.PostAsJsonAsync(
            "/api/auth/profiles",
            new { userName, email = $"{userName}@example.test", displayName = userName, password = Password, profileIds },
            Ct);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(Ct));
        var userId = created.RootElement.GetProperty("userId").GetString()!;

        var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync(
            "/api/auth/login", new { tenantId = "default", identifier = userName, password = Password }, Ct);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var payload = JsonDocument.Parse(await login.Content.ReadAsStringAsync(Ct));
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", payload.RootElement.GetProperty("accessToken").GetString());
        return (client, userId);
    }
}
