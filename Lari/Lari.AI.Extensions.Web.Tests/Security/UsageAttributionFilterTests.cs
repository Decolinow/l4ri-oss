using Lari.AI.Api.Security;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using System.Security.Claims;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

/// <summary>An authenticated request opens the usage scope of its caller, so what the request causes is billed to that user.</summary>
public sealed class UsageAttributionFilterTests
{
    private static async Task<ModelCallAttribution?> RunAsync(ClaimsPrincipal user)
    {
        var http = new DefaultHttpContext { User = user };
        var actionContext = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var executing = new ActionExecutingContext(actionContext, new List<IFilterMetadata>(), new Dictionary<string, object?>(), new object());
        ModelCallAttribution? seen = null;

        await new UsageAttributionFilter().OnActionExecutionAsync(executing, () =>
        {
            seen = ModelCallUsageScope.Current;
            return Task.FromResult(new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), new object()));
        });

        Assert.Null(ModelCallUsageScope.Current);
        return seen;
    }

    [Fact]
    public async Task AnAuthenticatedCallerIsTheUserOfTheRequestScope()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "u1"), new Claim(LariClaimTypes.TenantId, "tenant-a")], "test"));

        var seen = await RunAsync(user);

        Assert.Equal(("tenant-a", "u1"), (seen!.TenantId, seen.UserId));
    }

    [Fact]
    public async Task ACallerWithoutATenantClaimOrAnAnonymousRequestOpensNoScope()
    {
        var withoutTenant = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "u1")], "test"));

        Assert.Null(await RunAsync(withoutTenant));
        Assert.Null(await RunAsync(new ClaimsPrincipal(new ClaimsIdentity())));
    }
}
