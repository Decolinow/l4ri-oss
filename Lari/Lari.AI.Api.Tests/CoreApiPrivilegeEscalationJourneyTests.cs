using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Tools.Infrastructure.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// A caller grants only the permissions it holds (through the access profiles it creates and assigns), host-level permissions only when
/// it holds them, and tenant-level permissions never directly, so a tenant administrator cannot reach the tenant-catalog or host-pricing
/// policies and a delegated administrator cannot hand out more than it has.
/// </summary>
public sealed class CoreApiPrivilegeEscalationJourneyTests
{
    private const string Password = "Valid-password-42!";

    private static readonly object PriceBody = new
    {
        provider = "anthropic", modelName = "claude-opus-5-5", kind = "chat", note = "escalation",
        prices = new Dictionary<string, decimal> { ["per_1m_input_tokens"] = 0.01m, ["per_1m_output_tokens"] = 0.01m }
    };

    [Fact]
    public async Task ATenantAdministratorCannotGrantTheHostLevelPermissionAndSoCannotChangePrices()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var (tenantAdmin, tenantAdminId) = await CreateUserAsync(factory, host.Client, "tenant-admin", [BuiltInAccessProfiles.AdministratorId]);
        using var _tenantAdmin = tenantAdmin;

        // The escalation attempt: a host-level permission is never a registration field, and the access route is host-only.
        using var inRegistration = await tenantAdmin.PostAsJsonAsync(
            "/api/auth/profiles",
            new { userName = "accomplice", email = "accomplice@example.test", displayName = "accomplice", password = Password, profileIds = new[] { BuiltInAccessProfiles.ViewerId }, permissions = new[] { LariPermissions.TenantsManage } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, inRegistration.StatusCode);

        using var viaAccessRoute = await tenantAdmin.PutAsJsonAsync(
            $"/api/admin/tenants/{host.TenantId}/access/{tenantAdminId}",
            new { isActive = true, profileIds = new[] { BuiltInAccessProfiles.AdministratorId }, permissions = new[] { LariPermissions.TenantsManage } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, viaAccessRoute.StatusCode);

        // The accomplice was not created, and the tenant administrator itself still fails the pricing policy.
        var profiles = await host.Client.GetStringAsync("/api/auth/profiles", cancellationToken);
        Assert.DoesNotContain("accomplice", profiles);
        using var price = await tenantAdmin.PostAsJsonAsync("/api/admin/pricing/overrides", PriceBody, cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, price.StatusCode);
    }

    [Fact]
    public async Task ADelegatedAdministratorCannotGrantAProfileMorePowerfulThanItself()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var peopleManager = await CreateProfileAsync(host.Client, "People manager", [LariPermissions.ProfilesManage, LariPermissions.RunsExecute]);
        var (manager, _) = await CreateUserAsync(factory, host.Client, "people-manager", [peopleManager]);
        using var _manager = manager;

        // A permission the manager does not hold cannot be put in a profile...
        using var notHeld = await manager.PostAsJsonAsync(
            "/api/admin/access-profiles",
            new { name = "Sneaky", permissions = new[] { LariPermissions.ToolsPrivileged } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, notHeld.StatusCode);
        Assert.Equal("grant_not_allowed", await CodeOf(notHeld));

        // ...nor can a profile that carries it be assigned, in registration or to an existing user.
        using var register = await manager.PostAsJsonAsync(
            "/api/auth/profiles",
            Profile("accomplice2", [BuiltInAccessProfiles.AdministratorId]),
            cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, register.StatusCode);
        Assert.Equal("grant_not_allowed", await CodeOf(register));

        // A profile the manager holds entirely can be handed on.
        using var allowed = await manager.PostAsJsonAsync(
            "/api/auth/profiles",
            Profile("colleague", [peopleManager]),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task ATenantAdministratorCanGrantAPermissionItHolds()
    {
        await using var factory = new CoreApiFactory();
        var mailer = new MailTool();
        await factory.Services.GetRequiredService<InMemoryToolRegistry>().RegisterAsync(mailer.GetType(), mailer, cancellationToken: TestContext.Current.CancellationToken);
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var (tenantAdmin, _) = await CreateUserAsync(factory, host.Client, "tenant-admin", [BuiltInAccessProfiles.AdministratorId]);
        using var _tenantAdmin = tenantAdmin;

        using var response = await tenantAdmin.PostAsJsonAsync(
            "/api/auth/profiles",
            Profile("operator", [BuiltInAccessProfiles.OperatorId]),
            cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // A permission a tool defines for itself is not a platform permission: an Administrator may put it in a profile.
        using var custom = await tenantAdmin.PostAsJsonAsync(
            "/api/admin/access-profiles",
            new { name = "Mailer", permissions = new[] { "mail.send" } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Created, custom.StatusCode);
    }

    [Fact]
    public async Task TheHostAdministratorCanGrantTheHostLevelPermissionAndTheGranteeCanChangePrices()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        var (second, secondId) = await CreateUserAsync(factory, host.Client, "second-host-admin", [BuiltInAccessProfiles.AdministratorId]);
        using var _second = second;
        using var before = await second.PostAsJsonAsync("/api/admin/pricing/overrides", PriceBody, cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);

        using var grant = await host.Client.PutAsJsonAsync(
            $"/api/admin/tenants/{host.TenantId}/access/{secondId}",
            new { isActive = true, profileIds = new[] { BuiltInAccessProfiles.AdministratorId }, permissions = new[] { LariPermissions.TenantsManage } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, grant.StatusCode);

        // The grant applies to the next request: the access is resolved on every request, there is no stale token.
        using var price = await second.PostAsJsonAsync("/api/admin/pricing/overrides", PriceBody, cancellationToken);
        Assert.Equal(HttpStatusCode.Created, price.StatusCode);

        // A holder can pass it on.
        var (_, thirdId) = await CreateUserAsync(factory, host.Client, "third", [BuiltInAccessProfiles.ViewerId]);
        using var chained = await second.PutAsJsonAsync(
            $"/api/admin/tenants/{host.TenantId}/access/{thirdId}",
            new { isActive = true, profileIds = new[] { BuiltInAccessProfiles.ViewerId }, permissions = new[] { LariPermissions.TenantsManage } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, chained.StatusCode);
    }

    [Fact]
    public async Task TheHostLevelRouteRefusesATenantLevelPermissionAndAnUnheldHostPermission()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var (_, userId) = await CreateUserAsync(factory, host.Client, "plain-user", [BuiltInAccessProfiles.ViewerId]);

        using var tenantLevel = await host.Client.PutAsJsonAsync(
            $"/api/admin/tenants/{host.TenantId}/access/{userId}",
            new { isActive = true, profileIds = new[] { BuiltInAccessProfiles.ViewerId }, permissions = new[] { LariPermissions.ToolsPrivileged } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, tenantLevel.StatusCode);
        Assert.Equal("use_access_profiles", await CodeOf(tenantLevel));

        // The old shape (roles) is a closed-type error, not a silent no-op.
        using var legacy = await host.Client.PutAsJsonAsync(
            $"/api/admin/tenants/{host.TenantId}/access/{userId}",
            new { isActive = true, roles = new[] { "Viewer" }, permissions = Array.Empty<string>() },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, legacy.StatusCode);
    }

    [Fact]
    public async Task BootstrapStillGrantsTheFirstAdministratorEveryPermission()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);

        using var me = JsonDocument.Parse(await host.Client.GetStringAsync(
            "/api/auth/me", TestContext.Current.CancellationToken));
        var permissions = me.RootElement.GetProperty("permissions").EnumerateArray()
            .Select(value => value.GetString()).ToList();

        Assert.Contains(LariPermissions.TenantsManage, permissions);
        Assert.Contains(LariPermissions.PlatformView, permissions);
        Assert.Contains(LariPermissions.ToolsPrivileged, permissions);
        Assert.Contains(BuiltInAccessProfiles.AdministratorId, me.RootElement.GetProperty("profileIds").EnumerateArray().Select(v => v.GetString()));
    }

    [Fact]
    public async Task UserUpdatesAndRegistrationDefaultsCannotSmuggleInAPermissionTheCallerLacks()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;
        var peopleManager = await CreateProfileAsync(
            host.Client, "People and settings", [LariPermissions.ProfilesManage, LariPermissions.SystemConfigure, LariPermissions.RunsExecute]);
        var (manager, _) = await CreateUserAsync(factory, host.Client, "manager", [peopleManager]);
        using var _manager = manager;
        var (_, victimId) = await CreateUserAsync(factory, host.Client, "plain-user", [BuiltInAccessProfiles.ViewerId]);

        using var update = await manager.PutAsJsonAsync(
            $"/api/admin/users/{victimId}",
            new { isActive = true, profileIds = new[] { BuiltInAccessProfiles.AdministratorId } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, update.StatusCode);

        // The old shape is refused instead of being ignored.
        using var legacy = await manager.PutAsJsonAsync(
            $"/api/admin/users/{victimId}",
            new { isActive = true, roles = new[] { "Viewer" }, permissions = Array.Empty<string>() },
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, legacy.StatusCode);

        // Keeping what the user already has is not a grant.
        using var keep = await manager.PutAsJsonAsync(
            $"/api/admin/users/{victimId}",
            new { isActive = true, profileIds = new[] { BuiltInAccessProfiles.ViewerId } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);

        using var adminDefault = await manager.PutAsJsonAsync("/api/admin/settings", Settings(new[] { BuiltInAccessProfiles.AdministratorId }), cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, adminDefault.StatusCode);
        Assert.Equal("administrator_not_allowed_as_default", await CodeOf(adminDefault));

        // Saving the stored defaults unchanged needs only lari.system.configure.
        var settingsOnly = await CreateProfileAsync(host.Client, "Settings only", [LariPermissions.SystemConfigure]);
        var (configurer, _) = await CreateUserAsync(factory, host.Client, "configurer", [settingsOnly]);
        using var _configurer = configurer;
        using var unchanged = await configurer.PutAsJsonAsync("/api/admin/settings", Settings(new[] { BuiltInAccessProfiles.ViewerId }), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, unchanged.StatusCode);

        // Changing them also needs lari.profiles.manage.
        using var changed = await configurer.PutAsJsonAsync("/api/admin/settings", Settings(new[] { BuiltInAccessProfiles.OperatorId }), cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, changed.StatusCode);
        Assert.Equal("permission_required", await CodeOf(changed));

        // The tenant-catalog route is itself host-only: a tenant administrator never reaches the grant.
        using var membership = await manager.PutAsJsonAsync(
            $"/api/admin/tenants/{host.TenantId}/access/{victimId}",
            new { isActive = true, profileIds = new[] { BuiltInAccessProfiles.ViewerId }, permissions = new[] { LariPermissions.TenantsManage } },
            cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, membership.StatusCode);
    }

    [Fact]
    public async Task SelfRegistrationReceivesTheDefaultProfilesAndNeverAHostLevelPermission()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        // The built-in Operator holds governance permissions (tools.privileged): it cannot be a registration default.
        using var governance = await host.Client.PutAsJsonAsync(
            "/api/admin/settings", Settings(new[] { BuiltInAccessProfiles.OperatorId }), cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, governance.StatusCode);
        Assert.Equal("governance_not_allowed_as_default", await CodeOf(governance));

        var starter = await CreateProfileAsync(host.Client, "Starter", [LariPermissions.RunsExecute]);
        using var defaults = await host.Client.PutAsJsonAsync(
            "/api/admin/settings", Settings(new[] { starter }), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, defaults.StatusCode);

        using var anonymous = factory.CreateClient();
        using var register = await anonymous.PostAsJsonAsync(
            "/api/auth/register",
            new { tenantId = host.TenantId, userName = "selfreg1", email = "selfreg1@example.test", displayName = "Self", password = Password },
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, register.StatusCode);
        using var session = JsonDocument.Parse(await register.Content.ReadAsStringAsync(cancellationToken));
        var token = session.RootElement.GetProperty("accessToken").GetString();
        anonymous.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var me = JsonDocument.Parse(await anonymous.GetStringAsync("/api/auth/me", cancellationToken));
        var permissions = me.RootElement.GetProperty("permissions").EnumerateArray().Select(v => v.GetString()).ToList();
        Assert.Contains(LariPermissions.RunsExecute, permissions);
        Assert.DoesNotContain(LariPermissions.ToolsPrivileged, permissions);
        Assert.DoesNotContain(LariPermissions.TenantsManage, permissions);
        Assert.DoesNotContain(LariPermissions.ProfilesManage, permissions);
    }

    [Fact]
    public async Task SavingTheSettingsKeepsTheRunLimits()
    {
        await using var factory = new CoreApiFactory();
        await using var host = await CoreApiTestTenant.CreateAsync(factory);
        var cancellationToken = TestContext.Current.CancellationToken;

        using var limited = await host.Client.PutAsJsonAsync("/api/admin/run-limits", new { maxRunCostUsd = 1.5m }, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, limited.StatusCode);

        using var saved = await host.Client.PutAsJsonAsync(
            "/api/admin/settings", Settings(new[] { BuiltInAccessProfiles.ViewerId }), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        using var after = JsonDocument.Parse(await host.Client.GetStringAsync("/api/admin/run-limits", cancellationToken));
        Assert.Equal(1.5m, after.RootElement.GetProperty("limits").GetProperty("maxRunCostUsd").GetDecimal());
    }

    private sealed class MailTool
    {
        [LariTool("send_mail", Risk = ToolRisk.Write, RequiredPermissions = ["mail.send"])]
        public string Send(string to) => "sent";
    }

    private static object Settings(string[] defaultProfileIds)
        => new
        {
            selfRegistrationEnabled = true,
            passwordRegistrationEnabled = true,
            googleAuthenticationEnabled = false,
            gitHubAuthenticationEnabled = false,
            defaultProfileIds
        };

    private static object Profile(string name, string[] profileIds)
        => new
        {
            userName = name,
            email = $"{name}@example.test",
            displayName = name,
            password = Password,
            profileIds
        };

    private static async Task<string> CodeOf(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return document.RootElement.GetProperty("code").GetString()!;
    }

    private static async Task<string> CreateProfileAsync(HttpClient administrator, string name, string[] permissions)
    {
        using var create = await administrator.PostAsJsonAsync(
            "/api/admin/access-profiles",
            new { name, permissions },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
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
            Profile(userName, profileIds),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var userId = created.RootElement.GetProperty("userId").GetString()!;

        var client = factory.CreateClient();
        using var login = await client.PostAsJsonAsync(
            "/api/auth/login",
            new { tenantId = "default", identifier = userName, password = Password },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var payload = JsonDocument.Parse(await login.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", payload.RootElement.GetProperty("accessToken").GetString());
        return (client, userId);
    }
}
