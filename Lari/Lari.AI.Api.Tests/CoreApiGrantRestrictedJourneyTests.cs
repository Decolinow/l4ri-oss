using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// Grant-restricted permissions over HTTP: a module declares <c>sample.module.privileged</c> grant-restricted through
/// <see cref="IPermissionCatalogContributor"/>; an Administrator who does not hold it cannot grant it through any route, the host-seeded
/// bootstrap administrator can, and the refusals carry the reason and reach the audit trail.
/// </summary>
public sealed class CoreApiGrantRestrictedJourneyTests
{
    private const string Password = "Valid-password-42!";
    private const string Restricted = "sample.module.privileged";
    private const string Plain = "sample.module.review";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class SampleModule : IPermissionCatalogContributor
    {
        public IReadOnlyList<PermissionContribution> GetPermissions(string tenantId)
            =>
            [
                new PermissionContribution(Restricted, "Privileged sample operations", "Separation of duties.", "sample", "Sample") { RestrictedGrant = true },
                new PermissionContribution(Plain, "Review sample cases", "Ordinary.", "sample", "Sample")
            ];
    }

    private static CoreApiFactory Factory(string? bootstrapRestricted)
    {
        var settings = new Dictionary<string, string?>();
        if (bootstrapRestricted is not null)
        {
            settings["Authentication:BootstrapRestrictedPermissions"] = bootstrapRestricted;
        }

        return new CoreApiFactory
        {
            Settings = settings,
            TestServiceConfiguration = services => services.AddSingleton<IPermissionCatalogContributor, SampleModule>()
        };
    }

    [Fact]
    public async Task TheBootstrapAdministratorHoldsTheRestrictedPermissionAndASecondAdministratorDoesNot()
    {
        await using var factory = Factory(Restricted);
        await using var holder = await CoreApiTestTenant.CreateAsync(factory);
        var (administrator, administratorId) = await CreateUserAsync(factory, holder.Client, "plain-admin", ["administrator"]);
        using var _administrator = administrator;

        var holderEntry = await PermissionEntryAsync(holder.Client, Restricted);
        Assert.True(holderEntry.GetProperty("grantable").GetBoolean());
        Assert.True(holderEntry.GetProperty("restrictedGrant").GetBoolean());
        Assert.Equal(JsonValueKind.Null, holderEntry.GetProperty("grantReason").ValueKind);

        var adminEntry = await PermissionEntryAsync(administrator, Restricted);
        Assert.False(adminEntry.GetProperty("grantable").GetBoolean());
        Assert.True(adminEntry.GetProperty("restrictedGrant").GetBoolean());
        Assert.Equal("restricted_grant", adminEntry.GetProperty("grantReason").GetString());
        var plain = await PermissionEntryAsync(administrator, Plain);
        Assert.True(plain.GetProperty("grantable").GetBoolean());
        Assert.False(plain.GetProperty("restrictedGrant").GetBoolean());
        var platform = await PermissionEntryAsync(administrator, LariPermissions.AuditRead);
        Assert.True(platform.GetProperty("grantable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, platform.GetProperty("grantReason").ValueKind);

        // The built-in Administrator profile never lists the restricted id, even for the person who holds it through another profile.
        var profiles = await holder.Client.GetFromJsonAsync<JsonElement>("/api/admin/access-profiles", JsonOptions, Ct);
        var builtIn = profiles.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("id").GetString() == "administrator");
        Assert.DoesNotContain(Restricted, builtIn.GetProperty("permissions").EnumerateArray().Select(item => item.GetString()));
        var bootstrapProfile = profiles.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("name").GetString() == "Bootstrap restricted permissions");
        Assert.False(bootstrapProfile.GetProperty("builtIn").GetBoolean());
        Assert.Equal([Restricted], bootstrapProfile.GetProperty("permissions").EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.False(string.IsNullOrEmpty(administratorId));
    }

    [Fact]
    public async Task AnAdministratorWithoutThePermissionIsRefusedOnEveryGrantRouteAndAHolderIsNot()
    {
        await using var factory = Factory(Restricted);
        await using var holder = await CoreApiTestTenant.CreateAsync(factory);
        var (administrator, _) = await CreateUserAsync(factory, holder.Client, "plain-admin", ["administrator"]);
        using var _administrator = administrator;
        var (member, memberId) = await CreateUserAsync(factory, holder.Client, "member", ["viewer"]);
        using var _member = member;

        // Create.
        using var create = await administrator.PostAsJsonAsync("/api/admin/access-profiles", new { name = "Sample grab", permissions = new[] { Plain, Restricted } }, Ct);
        await AssertRefusalAsync(create, HttpStatusCode.Forbidden, "grant_not_allowed", Restricted);

        // A holder creates the profile; an Administrator without the permission cannot edit, delete or assign it, and clones it without it.
        using var made = await holder.Client.PostAsJsonAsync("/api/admin/access-profiles", new { name = "Sample lead", permissions = new[] { Plain, Restricted } }, Ct);
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        var profile = await made.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
        var profileId = profile.GetProperty("id").GetString()!;

        using var edit = await administrator.PutAsJsonAsync(
            $"/api/admin/access-profiles/{profileId}",
            new { name = "Sample lead", permissions = new[] { Plain }, version = profile.GetProperty("version").GetInt64() },
            Ct);
        await AssertRefusalAsync(edit, HttpStatusCode.Forbidden, "profile_more_powerful", Restricted);
        using var delete = await administrator.DeleteAsync($"/api/admin/access-profiles/{profileId}", Ct);
        await AssertRefusalAsync(delete, HttpStatusCode.Forbidden, "profile_more_powerful", Restricted);

        using var clone = await administrator.PostAsJsonAsync($"/api/admin/access-profiles/{profileId}/clone", new { name = "Sample copy" }, Ct);
        Assert.Equal(HttpStatusCode.Created, clone.StatusCode);
        var cloned = await clone.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
        Assert.Equal([Restricted], cloned.GetProperty("droppedPermissions").EnumerateArray().Select(item => item.GetString()).ToArray());
        Assert.Equal([Plain], cloned.GetProperty("permissions").EnumerateArray().Select(item => item.GetString()).ToArray());

        // Assign: the users route and the registration route.
        using var assign = await administrator.PutAsJsonAsync($"/api/admin/users/{memberId}", new { isActive = true, profileIds = new[] { "viewer", profileId } }, Ct);
        await AssertRefusalAsync(assign, HttpStatusCode.Forbidden, "grant_not_allowed", Restricted);
        var userName = $"reg-{Guid.NewGuid():N}"[..20];
        using var register = await administrator.PostAsJsonAsync(
            "/api/auth/profiles",
            new { userName, email = $"{userName}@example.test", displayName = userName, password = Password, profileIds = new[] { profileId } },
            Ct);
        await AssertRefusalAsync(register, HttpStatusCode.Forbidden, "grant_not_allowed", Restricted);

        // The holder may.
        using var allowed = await holder.Client.PutAsJsonAsync($"/api/admin/users/{memberId}", new { isActive = true, profileIds = new[] { "viewer", profileId } }, Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var assigned = await allowed.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
        Assert.Contains(Restricted, assigned.GetProperty("permissions").EnumerateArray().Select(item => item.GetString()));

        // Audit: every refusal carries the reason; the successful grant lists restrictedGranted.
        var audit = await holder.Client.GetFromJsonAsync<JsonElement>("/api/admin/security-audit?limit=200", JsonOptions, Ct);
        var entries = audit.ValueKind == JsonValueKind.Array ? audit : audit.GetProperty("items");
        var refusals = entries.EnumerateArray().Where(entry => entry.GetProperty("action").GetString() == "AccessGrantRefused").ToArray();
        Assert.True(refusals.Length >= 5, $"expected at least 5 refusals, got {refusals.Length}");
        Assert.All(refusals, entry => Assert.Contains("restricted_grant", entry.GetRawText(), StringComparison.Ordinal));
        Assert.Contains(
            entries.EnumerateArray(),
            entry => entry.GetProperty("action").GetString() == "AccessProfileCreated" && entry.GetRawText().Contains("restrictedGranted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithoutTheBootstrapSettingNobodyHoldsTheRestrictedPermissionAndTheAdministratorIsRefused()
    {
        await using var factory = Factory(bootstrapRestricted: null);
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);

        var entry = await PermissionEntryAsync(admin.Client, Restricted);
        Assert.False(entry.GetProperty("grantable").GetBoolean());
        Assert.Equal("restricted_grant", entry.GetProperty("grantReason").GetString());
        using var create = await admin.Client.PostAsJsonAsync("/api/admin/access-profiles", new { name = "Sample lead", permissions = new[] { Restricted } }, Ct);
        await AssertRefusalAsync(create, HttpStatusCode.Forbidden, "grant_not_allowed", Restricted);
        var profiles = await admin.Client.GetFromJsonAsync<JsonElement>("/api/admin/access-profiles", JsonOptions, Ct);
        Assert.DoesNotContain(profiles.GetProperty("items").EnumerateArray(), item => item.GetProperty("name").GetString() == "Bootstrap restricted permissions");
    }

    [Fact]
    public async Task AHostWithoutAContributorListsNoRestrictedPermissionAndKeepsTheAdministratorShortcutForToolIds()
    {
        await using var factory = new CoreApiFactory();
        await using var admin = await CoreApiTestTenant.CreateAsync(factory);

        var catalogue = await admin.Client.GetFromJsonAsync<JsonElement>("/api/admin/permissions", JsonOptions, Ct);
        var entries = catalogue.GetProperty("areas").EnumerateArray().SelectMany(area => area.GetProperty("permissions").EnumerateArray()).ToArray();
        Assert.NotEmpty(entries);
        Assert.All(entries, entry => Assert.False(entry.GetProperty("restrictedGrant").GetBoolean()));
        Assert.All(entries.Where(entry => entry.GetProperty("grantable").GetBoolean()), entry => Assert.Equal(JsonValueKind.Null, entry.GetProperty("grantReason").ValueKind));
    }

    [Theory]
    [InlineData("lari.audit.read")]
    [InlineData("lari.tenants.manage")]
    [InlineData("Not A Valid Id")]
    public async Task ABadBootstrapSettingIsRefusedBeforeAnythingIsWritten(string configured)
    {
        await using var factory = Factory(configured);
        using var client = factory.CreateClient();
        var body = new { tenantId = "default", userName = "first-admin", email = "first-admin@example.test", displayName = "First", password = Password };

        using var refused = await client.PostAsJsonAsync("/api/auth/bootstrap", body, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        using var document = JsonDocument.Parse(await refused.Content.ReadAsStringAsync(Ct));
        Assert.Equal("invalid_bootstrap_permission", document.RootElement.GetProperty("code").GetString());
        using var status = await client.GetAsync("/api/auth/status?tenantId=default", Ct);
        var state = await status.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, Ct);
        Assert.True(state.GetProperty("requiresBootstrap").GetBoolean());
    }

    private static async Task<JsonElement> PermissionEntryAsync(HttpClient client, string id)
    {
        var body = await client.GetFromJsonAsync<JsonElement>("/api/admin/permissions", JsonOptions, Ct);
        return body.GetProperty("areas").EnumerateArray()
            .SelectMany(area => area.GetProperty("permissions").EnumerateArray())
            .Single(entry => entry.GetProperty("id").GetString() == id)
            .Clone();
    }

    private static async Task AssertRefusalAsync(HttpResponseMessage response, HttpStatusCode status, string code, string permission)
    {
        Assert.Equal(status, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(code, document.RootElement.GetProperty("code").GetString());
        Assert.Equal(permission, document.RootElement.GetProperty("permission").GetString());
        Assert.Equal("restricted_grant", document.RootElement.GetProperty("reason").GetString());
        Assert.False(string.IsNullOrWhiteSpace(document.RootElement.GetProperty("message").GetString()));
    }

    private static async Task<(HttpClient Client, string UserId)> CreateUserAsync(
        CoreApiFactory factory,
        HttpClient creator,
        string namePrefix,
        string[] profileIds)
    {
        var userName = $"{namePrefix}-{Guid.NewGuid():N}"[..Math.Min(32, namePrefix.Length + 33)];
        using var create = await creator.PostAsJsonAsync(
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
