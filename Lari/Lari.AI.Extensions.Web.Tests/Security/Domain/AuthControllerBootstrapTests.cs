using Lari.AI.Api.Controllers;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using System.Reflection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security.Domain;

/// <summary>Covers S7.5: the opt-in tenant bootstrap allowlist.</summary>
public sealed class AuthControllerBootstrapTests
{
    private static AuthController CreateController(string? allowlist)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:TenantBootstrapAllowlist"] = allowlist,
            })
            .Build();

        return new AuthController(
            new PasswordAuthenticationService(new InMemoryUserAccessStore(), new InMemoryAuthenticationSessionStore()),
            new InMemoryUserAccessStore(),
            new InMemorySystemSettingsStore(),
            configuration);
    }

    private static BootstrapRequest Request(string tenantId)
        => new(tenantId, "admin", "admin@example.com", "Admin", "StrongPass!123");

    private static (AuthController Controller, InMemoryUserAccessStore Users) CreateSharedController()
    {
        var users = new InMemoryUserAccessStore();
        var settings = new InMemorySystemSettingsStore();
        var tenants = new InMemoryTenantStore();
        var globalSettings = new InMemoryGlobalSystemSettingsStore();
        var authentication = new PasswordAuthenticationService(
            users,
            new InMemoryAuthenticationSessionStore());
        var configuration = new ConfigurationBuilder().Build();
        return (
            new AuthController(
                authentication,
                users,
                settings,
                configuration,
                tenants,
                globalSettings),
            users);
    }

    private static (AuthController Controller, InMemoryTenantStore Tenants, InMemoryGlobalSystemSettingsStore Global) CreateStoreBackedController(string? allowlist)
    {
        var users = new InMemoryUserAccessStore();
        var tenants = new InMemoryTenantStore();
        var globalSettings = new InMemoryGlobalSystemSettingsStore();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:TenantBootstrapAllowlist"] = allowlist,
            })
            .Build();
        var controller = new AuthController(
            new PasswordAuthenticationService(users, new InMemoryAuthenticationSessionStore()),
            users,
            new InMemorySystemSettingsStore(),
            configuration,
            tenants,
            globalSettings);
        return (controller, tenants, globalSettings);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("true", true)]
    public async Task Bootstrap_LeavesSelfRegistrationClosedUnlessTheHostAsksForIt(string? configured, bool open)
    {
        var settings = new InMemorySystemSettingsStore();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Authentication:SelfRegistrationByDefault"] = configured })
            .Build();
        var users = new InMemoryUserAccessStore();
        var controller = new AuthController(
            new PasswordAuthenticationService(users, new InMemoryAuthenticationSessionStore()), users, settings, configuration);

        Assert.IsType<CreatedAtActionResult>(await controller.Bootstrap(Request("default"), TestContext.Current.CancellationToken));

        Assert.Equal(open, (await settings.GetAsync("default", TestContext.Current.CancellationToken)).SelfRegistrationEnabled);
    }

    [Fact]
    public async Task Bootstrap_RejectedByAllowlist_LeavesTenantAndGlobalSettingsUntouched()
    {
        var (controller, tenants, global) = CreateStoreBackedController("default");

        var rejected = await controller.Bootstrap(Request("other"), TestContext.Current.CancellationToken);

        Assert.Equal(403, Assert.IsType<ObjectResult>(rejected).StatusCode);
        Assert.Empty(await tenants.ListAsync(includeDeleted: true, TestContext.Current.CancellationToken));
        Assert.Equal(0, (await global.GetAsync(TestContext.Current.CancellationToken)).Version);

        var allowed = await controller.Bootstrap(Request("default"), TestContext.Current.CancellationToken);

        Assert.IsType<CreatedAtActionResult>(allowed);
        var settings = await global.GetAsync(TestContext.Current.CancellationToken);
        Assert.Equal("default", settings.FirstTenantId);
    }

    [Fact]
    public async Task Bootstrap_WithInvalidPassword_ReturnsBadRequestAndWritesNothing()
    {
        var (controller, tenants, global) = CreateStoreBackedController(allowlist: null);

        var result = await controller.Bootstrap(
            new BootstrapRequest("default", "admin", "admin@example.com", "Admin", "short"),
            TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(await tenants.ListAsync(includeDeleted: true, TestContext.Current.CancellationToken));
        Assert.Equal(0, (await global.GetAsync(TestContext.Current.CancellationToken)).Version);
    }

    [Fact]
    public async Task Bootstrap_ForTenantOtherThanFirst_StillReturnsConflict()
    {
        var (controller, _, _) = CreateStoreBackedController(allowlist: null);
        await controller.Bootstrap(Request("default"), TestContext.Current.CancellationToken);

        var result = await controller.Bootstrap(Request("second"), TestContext.Current.CancellationToken);

        Assert.IsType<ConflictObjectResult>(result);
    }

    [Fact]
    public async Task Bootstrap_WithNoAllowlistConfigured_AllowsAnyTenant()
    {
        var controller = CreateController(allowlist: null);

        var result = await controller.Bootstrap(Request("any-tenant"), CancellationToken.None);

        Assert.IsType<CreatedAtActionResult>(result);
    }

    [Fact]
    public async Task Bootstrap_WithAllowlistConfigured_RejectsTenantNotOnIt()
    {
        var controller = CreateController(allowlist: "tenant-a, tenant-b");

        var result = await controller.Bootstrap(Request("tenant-c"), CancellationToken.None);

        var statusResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(403, statusResult.StatusCode);
    }

    [Fact]
    public async Task Bootstrap_WithAllowlistConfigured_AllowsTenantOnIt()
    {
        var controller = CreateController(allowlist: "tenant-a, tenant-b");

        var result = await controller.Bootstrap(Request("tenant-b"), CancellationToken.None);

        Assert.IsType<CreatedAtActionResult>(result);
    }

    [Fact]
    public async Task Bootstrap_WithAllowlistConfigured_IsCaseInsensitive()
    {
        var controller = CreateController(allowlist: "Tenant-A");

        var result = await controller.Bootstrap(Request("tenant-a"), CancellationToken.None);

        Assert.IsType<CreatedAtActionResult>(result);
    }

    [Fact]
    public async Task Bootstrap_CreatesFirstTenant_AndStatusReportsSingleTenantMode()
    {
        var (controller, _) = CreateSharedController();

        var bootstrap = await controller.Bootstrap(
            Request("first-tenant"),
            TestContext.Current.CancellationToken);
        var status = await controller.Status(
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.IsType<CreatedAtActionResult>(bootstrap);
        var response = Assert.IsType<OkObjectResult>(status).Value!;
        Assert.Equal("SingleTenant", response.GetType().GetProperty("tenantMode")!.GetValue(response));
        Assert.Equal("first-tenant", response.GetType().GetProperty("tenantId")!.GetValue(response));
    }

    [Fact]
    public async Task Login_RejectsTenantDifferentFromFirstTenantInSingleTenantMode()
    {
        var (controller, _) = CreateSharedController();
        await controller.Bootstrap(
            Request("first-tenant"),
            TestContext.Current.CancellationToken);

        var result = await controller.Login(
            new LoginRequest(
                "other-tenant",
                Email: null,
                UserName: null,
                Identifier: "admin",
                Password: "StrongPass!123"),
            TestContext.Current.CancellationToken);

        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        Assert.Equal(401, unauthorized.StatusCode);
    }

    [Fact]
    public void LoginAndMfaVerificationUseTheSharedHostRateLimitPolicy()
    {
        var loginPolicy = typeof(AuthController)
            .GetMethod(nameof(AuthController.Login))!
            .GetCustomAttributes(typeof(EnableRateLimitingAttribute), inherit: true)
            .Cast<EnableRateLimitingAttribute>()
            .Single();
        var mfaPolicy = typeof(AuthController)
            .GetMethod(nameof(AuthController.VerifyMfa))!
            .GetCustomAttributes(typeof(EnableRateLimitingAttribute), inherit: true)
            .Cast<EnableRateLimitingAttribute>()
            .Single();

        Assert.Equal(LariRateLimitPolicyNames.AuthPolicy, loginPolicy.PolicyName);
        Assert.Equal(LariRateLimitPolicyNames.AuthPolicy, mfaPolicy.PolicyName);
    }
}
