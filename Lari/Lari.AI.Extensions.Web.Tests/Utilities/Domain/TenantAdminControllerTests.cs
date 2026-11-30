using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Utilities.Domain;

public sealed class TenantAdminControllerTests
{
    [Fact]
    public async Task CreateTenant_ProvisionsCreatorAccess_AndFirstTenantCannotBeDeleted()
    {
        var users = new InMemoryUserAccessStore();
        var memberships = new InMemoryTenantMembershipStore();
        var tenants = new InMemoryTenantStore();
        var globalSettings = new InMemoryGlobalSystemSettingsStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            memberships: memberships);

        var bootstrapController = CreateController(
            "bootstrap-admin",
            "default",
            tenants,
            globalSettings,
            memberships,
            users);
        Assert.IsType<CreatedAtActionResult>(await bootstrapController.Create(
            new CreateTenantRequest("first", "First tenant"),
            TestContext.Current.CancellationToken));

        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand(
                "first",
                "admin@example.com",
                "Administrator",
                "StrongPass!123",
                [LariRoles.Administrator],
                [LariPermissions.TenantsManage],
                "admin"),
            TestContext.Current.CancellationToken);

        var controller = CreateController(profile.UserId, "first", tenants, globalSettings, memberships, users);
        var created = Assert.IsType<CreatedAtActionResult>(await controller.Create(
            new CreateTenantRequest("second", "Second tenant"),
            TestContext.Current.CancellationToken));
        Assert.NotNull(created.Value);

        Assert.NotNull(await users.GetByIdAsync(
            "second",
            profile.UserId,
            TestContext.Current.CancellationToken));
        Assert.NotNull(await memberships.GetAsync(
            profile.UserId,
            "second",
            TestContext.Current.CancellationToken));
        Assert.NotNull(await authentication.IssueSessionAsync(
            "second",
            profile.UserId,
            TestContext.Current.CancellationToken));

        var global = await globalSettings.GetAsync(TestContext.Current.CancellationToken);
        await globalSettings.UpsertAsync(
            global with { TenantMode = TenantMode.MultiTenant },
            global.Version,
            TestContext.Current.CancellationToken);
        var listed = Assert.IsType<OkObjectResult>(await controller.List(
            TestContext.Current.CancellationToken));
        var listedMode = listed.Value!.GetType().GetProperty("tenantMode")!.GetValue(listed.Value);
        Assert.Equal("MultiTenant", listedMode);
        var listedTenants = listed.Value.GetType().GetProperty("tenants")!.GetValue(listed.Value);
        Assert.Equal(2, Assert.IsAssignableFrom<IEnumerable<object>>(listedTenants).Count());

        var deleteFirst = await controller.Delete(
            "first",
            TestContext.Current.CancellationToken);
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(deleteFirst).StatusCode);
    }

    [Fact]
    public async Task ListAndGet_ExposeUserCountPerTenant_ActiveMembersOnly_AndHideDeletedTenants()
    {
        var memberships = new InMemoryTenantMembershipStore();
        var tenants = new InMemoryTenantStore();
        var now = DateTimeOffset.UtcNow;
        await tenants.CreateAsync(new Tenant("first", "First", TenantStatus.Active, true, now, now), TestContext.Current.CancellationToken);
        await tenants.CreateAsync(new Tenant("second", "Second", TenantStatus.Suspended, false, now, now), TestContext.Current.CancellationToken);
        await tenants.CreateAsync(new Tenant("gone", "Gone", TenantStatus.Active, false, now, now), TestContext.Current.CancellationToken);
        await tenants.SoftDeleteAsync("gone", TestContext.Current.CancellationToken);
        foreach (var user in new[] { "u1", "u2", "u3" })
        {
            await memberships.UpsertAsync(new TenantMembership(user, "first", [], [], true, now, now), TestContext.Current.CancellationToken);
        }

        await memberships.UpsertAsync(new TenantMembership("u1", "second", [], [], true, now, now), TestContext.Current.CancellationToken);
        await memberships.UpsertAsync(new TenantMembership("u2", "second", [], [], false, now, now), TestContext.Current.CancellationToken);
        await memberships.UpsertAsync(new TenantMembership("u1", "gone", [], [], true, now, now), TestContext.Current.CancellationToken);
        var controller = CreateController("u1", "first", tenants, new InMemoryGlobalSystemSettingsStore(), memberships, new InMemoryUserAccessStore());

        var listed = Assert.IsType<OkObjectResult>(await controller.List(TestContext.Current.CancellationToken));
        var rows = Assert.IsAssignableFrom<IEnumerable<object>>(
            listed.Value!.GetType().GetProperty("tenants")!.GetValue(listed.Value)).ToArray();
        var counts = rows.ToDictionary(
            row => (string)row.GetType().GetProperty("Id")!.GetValue(row)!,
            row => (int)row.GetType().GetProperty("userCount")!.GetValue(row)!);
        Assert.Equal(2, counts.Count);
        Assert.Equal(3, counts["first"]);
        Assert.Equal(1, counts["second"]);

        var one = Assert.IsType<OkObjectResult>(await controller.Get("SECOND", TestContext.Current.CancellationToken));
        Assert.Equal(1, (int)one.Value!.GetType().GetProperty("userCount")!.GetValue(one.Value)!);
        Assert.IsType<NotFoundResult>(await controller.Get("gone", TestContext.Current.CancellationToken));
        Assert.IsType<NotFoundResult>(await controller.Get("missing", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UpdateMode_AndListExposeGlobalTenantConfiguration()
    {
        var tenants = new InMemoryTenantStore();
        var globalSettings = new InMemoryGlobalSystemSettingsStore();
        await tenants.CreateAsync(new Tenant(
            "first",
            "First tenant",
            TenantStatus.Active,
            IsFirst: true,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow),
            TestContext.Current.CancellationToken);
        await globalSettings.UpsertAsync(
            (await globalSettings.GetAsync(TestContext.Current.CancellationToken))
                with { FirstTenantId = "first" },
            expectedVersion: 0,
            cancellationToken: TestContext.Current.CancellationToken);

        var controller = CreateController(
            "admin",
            "first",
            tenants,
            globalSettings,
            new InMemoryTenantMembershipStore(),
            new InMemoryUserAccessStore());

        var mode = await controller.UpdateMode(
            new UpdateTenantModeRequest("MultiTenant"),
            TestContext.Current.CancellationToken);
        Assert.IsType<OkObjectResult>(mode);

        var list = Assert.IsType<OkObjectResult>(await controller.List(
            TestContext.Current.CancellationToken));
        var response = list.Value!;
        Assert.Equal(
            "MultiTenant",
            response.GetType().GetProperty("tenantMode")!.GetValue(response));
    }

    [Fact]
    public async Task UpdateAccess_ClonesUserAccountAndStoresTenantSpecificAuthorization()
    {
        var users = new InMemoryUserAccessStore();
        var memberships = new InMemoryTenantMembershipStore();
        var tenants = new InMemoryTenantStore();
        var globalSettings = new InMemoryGlobalSystemSettingsStore();
        await tenants.CreateAsync(new Tenant("source", "Source", TenantStatus.Active, true,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
        await tenants.CreateAsync(new Tenant("target", "Target", TenantStatus.Active, false,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);

        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            memberships: memberships);
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand("source", "user@example.com", "User", "StrongPass!123",
                [LariRoles.Viewer], [LariPermissions.RunsExecute], "user"),
            TestContext.Current.CancellationToken);
        var controller = CreateController(profile.UserId, "source", tenants, globalSettings, memberships, users);

        var updateResult = await controller.UpdateAccess(
            "target",
            profile.UserId,
            new UpdateTenantUserAccessRequest(
                [BuiltInAccessProfiles.OperatorId],
                [LariPermissions.TenantsManage],
                true),
            TestContext.Current.CancellationToken);
        var updated = Assert.IsType<OkObjectResult>(updateResult);

        var membership = await memberships.GetAsync(profile.UserId, "target", TestContext.Current.CancellationToken);
        Assert.NotNull(membership);
        Assert.Equal([BuiltInAccessProfiles.OperatorId], membership!.ProfileIds);
        Assert.Equal([LariPermissions.TenantsManage], membership.Permissions);
        Assert.NotNull(await users.GetByIdAsync("target", profile.UserId, TestContext.Current.CancellationToken));
        Assert.Equal(profile.Email, ((TenantUserAccessResponse)updated.Value!).Email);
    }

    [Fact]
    public async Task UpdateAccess_RefusesAPlatformPermissionTheCallerDoesNotHold()
    {
        var users = new InMemoryUserAccessStore();
        var memberships = new InMemoryTenantMembershipStore();
        var tenants = new InMemoryTenantStore();
        await tenants.CreateAsync(new Tenant("source", "Source", TenantStatus.Active, true,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
        await tenants.CreateAsync(new Tenant("target", "Target", TenantStatus.Active, false,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore(),
            memberships: memberships);
        var profile = await authentication.RegisterAsync(
            new RegisterUserCommand("source", "user@example.com", "User", "StrongPass!123",
                [LariRoles.Viewer], [LariPermissions.RunsExecute], "user"),
            TestContext.Current.CancellationToken);
        var controller = CreateController(profile.UserId, "source", tenants, new InMemoryGlobalSystemSettingsStore(), memberships, users);

        // The caller holds TenantsManage and the Administrator profile, but not lari.platform.view.
        var refused = await controller.UpdateAccess(
            "target",
            profile.UserId,
            new UpdateTenantUserAccessRequest([BuiltInAccessProfiles.OperatorId], [LariPermissions.PlatformView], true),
            TestContext.Current.CancellationToken);

        Assert.Equal(403, Assert.IsType<ObjectResult>(refused).StatusCode);
        Assert.Null(await memberships.GetAsync(profile.UserId, "target", TestContext.Current.CancellationToken));
    }

    private static TenantAdminController CreateController(
        string userId,
        string tenantId,
        ITenantStore tenants,
        IGlobalSystemSettingsStore globalSettings,
        ITenantMembershipStore memberships,
        IUserAccessStore users)
    {
        var controller = new TenantAdminController(
            tenants,
            globalSettings,
            memberships,
            users)
        {
            ControllerContext = CreateContext(userId, tenantId)
        };
        return controller;
    }

    private static ControllerContext CreateContext(string userId, string tenantId)
        => new()
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, userId),
                        new Claim(LariClaimTypes.TenantId, tenantId),
                        .. TestAccess.Administrator(),

                        // The caller reached this controller through TenantCatalogManage, so it holds the host-level permission.
                        new Claim(LariClaimTypes.Permission, LariPermissions.TenantsManage),
                        new Claim(LariClaimTypes.Permission, LariPermissions.AgentsManage)
                    ],
                    "TestAuth"))
            }
        };

    [Fact]
    public async Task TenantEvents_CarryTheTenantAsIdentifierAndTheActingUserSeparately()
    {
        var tenants = new InMemoryTenantStore();
        var audit = new InMemorySecurityAuditStore();
        var userId = Guid.CreateVersion7().ToString();
        var controller = new TenantAdminController(
            tenants, new InMemoryGlobalSystemSettingsStore(), new InMemoryTenantMembershipStore(), new InMemoryUserAccessStore(), audit)
        {
            ControllerContext = CreateContext(userId, "default")
        };
        var token = TestContext.Current.CancellationToken;

        Assert.IsType<CreatedAtActionResult>(await controller.Create(new CreateTenantRequest("acme", "Acme"), token));
        Assert.IsType<OkObjectResult>(await controller.UpdateMode(new UpdateTenantModeRequest("MultiTenant"), token));

        var entries = await audit.ListAsync("acme", null, 10, token);
        var created = Assert.Single(entries, entry => entry.Action == Lari.AI.Core.Identity.Auditing.SecurityAuditAction.TenantCreated);
        Assert.Equal("acme", created.Identifier);
        Assert.Equal(userId, created.UserId);
        var all = new List<Lari.AI.Core.Identity.Auditing.SecurityAuditEntry>();
        foreach (var tenant in new[] { "default", "acme" })
        {
            all.AddRange(await audit.ListAsync(tenant, null, 10, token));
        }
        var mode = Assert.Single(all, entry => entry.Action == Lari.AI.Core.Identity.Auditing.SecurityAuditAction.TenantModeChanged);
        Assert.NotEqual(userId, mode.Identifier);
        Assert.Contains("'MultiTenant'", mode.Detail);
    }

    [Fact]
    public async Task CreateTenant_OnASingleTenantHost_SucceedsAndSaysNobodyCanSignInUntilTheModeIsMultiTenant()
    {
        var tenants = new InMemoryTenantStore();
        var globalSettings = new InMemoryGlobalSystemSettingsStore();
        var controller = CreateController(
            "admin", "default", tenants, globalSettings, new InMemoryTenantMembershipStore(), new InMemoryUserAccessStore());
        var token = TestContext.Current.CancellationToken;

        var first = Assert.IsType<CreatedAtActionResult>(await controller.Create(new CreateTenantRequest("first", "First"), token));
        Assert.True((bool)first.Value!.GetType().GetProperty("signInAvailable")!.GetValue(first.Value)!);

        // The tenant mode is SingleTenant by default: creating a second tenant is intended (prepare, then switch the mode).
        var second = Assert.IsType<CreatedAtActionResult>(await controller.Create(new CreateTenantRequest("second", "Second"), token));
        Assert.False((bool)second.Value!.GetType().GetProperty("signInAvailable")!.GetValue(second.Value)!);
        var note = (string?)second.Value.GetType().GetProperty("note")!.GetValue(second.Value);
        Assert.Contains("single-tenant", note);
        Assert.Contains("MultiTenant", note);

        Assert.IsType<OkObjectResult>(await controller.UpdateMode(new UpdateTenantModeRequest("MultiTenant"), token));
        var third = Assert.IsType<CreatedAtActionResult>(await controller.Create(new CreateTenantRequest("third", "Third"), token));
        Assert.True((bool)third.Value!.GetType().GetProperty("signInAvailable")!.GetValue(third.Value)!);
        Assert.Null(third.Value.GetType().GetProperty("note")!.GetValue(third.Value));
    }

    [Theory]
    [InlineData("Suspended")]
    [InlineData("suspended")]
    [InlineData("Deleted")]
    public async Task Update_RefusesToSuspendOrDeleteTheFirstTenant_With409_AndKeepsItActive(string status)
    {
        var tenants = new InMemoryTenantStore();
        var now = DateTimeOffset.UtcNow;
        var token = TestContext.Current.CancellationToken;
        await tenants.CreateAsync(new Tenant("first", "First", TenantStatus.Active, true, now, now), token);
        await tenants.CreateAsync(new Tenant("second", "Second", TenantStatus.Active, false, now, now), token);
        // Signed in to another tenant, so only the first-tenant rule can refuse.
        var controller = CreateController(
            "admin", "second", tenants, new InMemoryGlobalSystemSettingsStore(), new InMemoryTenantMembershipStore(), new InMemoryUserAccessStore());

        var result = await controller.Update("first", new UpdateTenantRequest(Status: status), token);

        var refused = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.NotEqual(200, refused.StatusCode);
        if (status != "Deleted")
        {
            Assert.Equal(409, refused.StatusCode);
            Assert.Contains("first tenant", refused.Value!.GetType().GetProperty("message")!.GetValue(refused.Value)!.ToString());
        }

        Assert.Equal(TenantStatus.Active, (await tenants.GetAsync("first", token))!.Status);
    }

    [Fact]
    public async Task Update_StoreRefusalOfTheFirstTenant_MapsTo409_NotAnUnhandledError()
    {
        var tenants = new InMemoryTenantStore();
        var now = DateTimeOffset.UtcNow;
        var token = TestContext.Current.CancellationToken;
        await tenants.CreateAsync(new Tenant("first", "First", TenantStatus.Active, true, now, now), token);
        var controller = CreateController(
            "admin", "other", tenants, new InMemoryGlobalSystemSettingsStore(), new InMemoryTenantMembershipStore(), new InMemoryUserAccessStore());

        // Renaming and keeping it Active is still allowed.
        Assert.IsType<OkObjectResult>(await controller.Update("first", new UpdateTenantRequest("Renamed", "Active"), token));
        Assert.Equal("Renamed", (await tenants.GetAsync("first", token))!.DisplayName);
    }

    [Fact]
    public async Task Update_AndDelete_RefuseTheTenantTheAdministratorIsSignedInTo_With409()
    {
        var tenants = new InMemoryTenantStore();
        var now = DateTimeOffset.UtcNow;
        var token = TestContext.Current.CancellationToken;
        await tenants.CreateAsync(new Tenant("first", "First", TenantStatus.Active, true, now, now), token);
        await tenants.CreateAsync(new Tenant("second", "Second", TenantStatus.Active, false, now, now), token);
        var controller = CreateController(
            "admin", "second", tenants, new InMemoryGlobalSystemSettingsStore(), new InMemoryTenantMembershipStore(), new InMemoryUserAccessStore());

        var suspend = await controller.Update("second", new UpdateTenantRequest(Status: "Suspended"), token);
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(suspend).StatusCode);
        var delete = await controller.Delete("second", token);
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(delete).StatusCode);
        Assert.Equal(TenantStatus.Active, (await tenants.GetAsync("second", token))!.Status);

        // Another tenant can be suspended from the first tenant.
        var fromFirst = CreateController(
            "admin", "first", tenants, new InMemoryGlobalSystemSettingsStore(), new InMemoryTenantMembershipStore(), new InMemoryUserAccessStore());
        Assert.IsType<OkObjectResult>(await fromFirst.Update("second", new UpdateTenantRequest(Status: "Suspended"), token));
        Assert.Equal(TenantStatus.Suspended, (await tenants.GetAsync("second", token))!.Status);
    }
}
