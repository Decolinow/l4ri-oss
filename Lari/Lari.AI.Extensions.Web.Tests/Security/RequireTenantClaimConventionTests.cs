using System.Reflection;
using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

/// <summary>
/// Every tenant-scoped controller answers 401 to a principal without a tenant claim (never a shared "default" tenant) and behaves as before
/// with one. The controllers below are the only ones without the attribute, each for a stated reason.
/// </summary>
public sealed class RequireTenantClaimConventionTests
{
    // Controllers that are NOT tenant-scoped by [RequireTenantClaim], and why.
    private static readonly Dictionary<string, string> Exempt = new(StringComparer.Ordinal)
    {
        ["AuthController"] = "sign-in, sign-up and tenant switching run before a tenant is chosen (the single-tenant bootstrap/login path).",
        ["ExternalAuthController"] = "external sign-in runs before a tenant claim exists.",
        ["TenantAdminController"] = "manages tenants themselves and checks the claim in its own code (no default fallback).",
        ["IntegrationsAdminController"] = "already guarded by RequireIntegrationTenantIdActionFilter (401 without the claim).",
        ["UserMediaSharedController"] = "anonymous token route: the sealed access token names the tenant and owner, and a bad token answers 404.",
        ["BudgetsController"] = "answers 401 itself when the claim is missing.",
        ["McpClientMetadataController"] = "anonymous OAuth client ID document that authorization servers fetch without a session; holds no tenant data.",
        ["AlexaOAuthController"] = "anonymous account-linking routes: the tenant comes from the registered client, and sign-in happens on the page.",
        ["ChatLimitsController"] = "does not read the tenant.",
        ["EffectivePricingAdminController"] = "host-wide price catalogue; does not read the tenant.",
        ["EmbeddingPricingOverridesAdminController"] = "host-wide price overrides; does not read the tenant.",
        ["PricingCatalogAdminController"] = "host-wide price catalogue; does not read the tenant.",
        ["PricingOverridesAdminController"] = "host-wide price overrides; the audit trail records 'host' for a caller without a tenant.",
        ["PricingOverviewAdminController"] = "skips tenant-only data when the claim is missing; never defaults.",
    };

    private static IEnumerable<Type> Controllers()
        => typeof(RequireTenantClaimAttribute).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && typeof(ControllerBase).IsAssignableFrom(type));

    public static TheoryData<string> TenantScopedControllers()
    {
        var data = new TheoryData<string>();
        foreach (var type in Controllers().Where(type => !Exempt.ContainsKey(type.Name)).OrderBy(type => type.Name, StringComparer.Ordinal))
        {
            data.Add(type.Name);
        }

        return data;
    }

    [Fact]
    public void EveryControllerHasTheAttributeOrAStatedReasonNotToHaveIt()
    {
        var missing = Controllers()
            .Where(type => !Exempt.ContainsKey(type.Name) && type.GetCustomAttribute<RequireTenantClaimAttribute>() is null)
            .Select(type => type.Name)
            .ToList();

        Assert.Empty(missing);
        Assert.All(Exempt.Keys, name => Assert.Contains(Controllers(), type => type.Name == name));
    }

    [Theory]
    [MemberData(nameof(TenantScopedControllers))]
    public async Task ATokenWithoutATenantClaimGets401AndNeverReachesTheAction(string controllerName)
    {
        var (result, nextCalled) = await RunAsync(controllerName, Principal(withTenant: false));

        Assert.IsType<UnauthorizedResult>(result);
        Assert.False(nextCalled);
    }

    [Theory]
    [MemberData(nameof(TenantScopedControllers))]
    public async Task ATokenWithATenantClaimReachesTheActionAsBefore(string controllerName)
    {
        var (result, nextCalled) = await RunAsync(controllerName, Principal(withTenant: true));

        Assert.Null(result);
        Assert.True(nextCalled);
    }

    [Fact]
    public async Task AWhitespaceTenantClaimCountsAsMissing()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, "  ")], "test"));

        var (result, nextCalled) = await RunAsync(nameof(Lari.AI.Api.Controllers.AdminRunsController), principal);

        Assert.IsType<UnauthorizedResult>(result);
        Assert.False(nextCalled);
    }

    private static ClaimsPrincipal Principal(bool withTenant)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "u1") };
        if (withTenant)
        {
            claims.Add(new Claim(LariClaimTypes.TenantId, "t1"));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static async Task<(IActionResult? Result, bool NextCalled)> RunAsync(string controllerName, ClaimsPrincipal user)
    {
        var type = Controllers().Single(candidate => candidate.Name == controllerName);
        var factory = type.GetCustomAttribute<RequireTenantClaimAttribute>()!;
        var filter = Assert.IsAssignableFrom<IAsyncActionFilter>(factory.CreateInstance(new ServiceCollection().BuildServiceProvider()));

        var actionContext = new ActionContext(new DefaultHttpContext { User = user }, new RouteData(), new ActionDescriptor());
        var executing = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());
        var nextCalled = false;

        await filter.OnActionExecutionAsync(executing, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), new object()));
        });

        return (executing.Result, nextCalled);
    }
}
