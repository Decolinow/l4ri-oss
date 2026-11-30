using System.Reflection;
using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>The usage rollup routes: administrator only, the caller's own tenant, and the recompute outcomes map to 200, 400 and 409.</summary>
public sealed class UsageRollupsControllerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static UsageRollupsController CreateController(Mock<IUsageRollupAdminService> admin, Mock<IUsageRepricingService>? repricing = null)
    {
        var controller = new UsageRollupsController(admin.Object, (repricing ?? new Mock<IUsageRepricingService>()).Object);
        var identity = new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, "tenant-a")], "test");
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } };
        return controller;
    }

    private static readonly DateOnly Since = new(2026, 3, 1);
    private static readonly DateOnly Until = new(2026, 3, 9);

    [Fact]
    public void TheRoutesAreForAdministratorsOnly()
    {
        var authorize = typeof(UsageRollupsController).GetCustomAttribute<AuthorizeAttribute>();

        Assert.NotNull(authorize);
        Assert.Equal(LariPermissions.BillingManage, authorize!.Policy);
        Assert.Null(authorize.Roles);
        Assert.Equal("api/admin/analytics/usage/rollups", typeof(UsageRollupsController).GetCustomAttribute<RouteAttribute>()!.Template);
    }

    [Fact]
    public async Task TheStatusIsReadForTheCallersTenant()
    {
        var admin = new Mock<IUsageRollupAdminService>();
        var status = new UsageRollupStatus(true, true, null, null, 3, 1, null, null, null, 0, 0);
        admin.Setup(service => service.GetStatusAsync("tenant-a", It.IsAny<CancellationToken>())).ReturnsAsync(status);

        var result = await CreateController(admin).GetStatus(Ct);

        Assert.Same(status, Assert.IsType<OkObjectResult>(result).Value);
    }

    [Theory]
    [InlineData(UsageRecomputeOutcome.Marked, 200)]
    [InlineData(UsageRecomputeOutcome.IntervalTooLong, 400)]
    [InlineData(UsageRecomputeOutcome.NoStore, 400)]
    [InlineData(UsageRecomputeOutcome.BeforeRawPurge, 409)]
    public async Task TheRecomputeOutcomeMapsToItsStatusCode(UsageRecomputeOutcome outcome, int expected)
    {
        var admin = new Mock<IUsageRollupAdminService>();
        admin.Setup(service => service.RecomputeAsync("tenant-a", It.IsAny<string?>(), Since, Until, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UsageRecomputeResult(outcome, outcome == UsageRecomputeOutcome.Marked ? 4 : 0, outcome == UsageRecomputeOutcome.Marked ? null : "why"));

        var result = await CreateController(admin).Recompute(new UsageRollupsController.RecomputeRequest(Since, Until), Ct);

        Assert.Equal(expected, ((IStatusCodeActionResult)result).StatusCode);
    }

    [Theory]
    [InlineData(UsageRepriceOutcome.Done, 200)]
    [InlineData(UsageRepriceOutcome.IntervalTooLong, 400)]
    [InlineData(UsageRepriceOutcome.NoStore, 400)]
    [InlineData(UsageRepriceOutcome.BeforeRawPurge, 409)]
    public async Task TheRepriceOutcomeMapsToItsStatusCode(UsageRepriceOutcome outcome, int expected)
    {
        var repricing = new Mock<IUsageRepricingService>();
        repricing.Setup(service => service.RepriceAsync("tenant-a", It.IsAny<string?>(), Since, Until, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UsageRepriceResult(outcome, 5, 2, 1, 1, 1, true, outcome == UsageRepriceOutcome.Done ? null : "why"));

        var result = await CreateController(new Mock<IUsageRollupAdminService>(), repricing)
            .Reprice(new UsageRollupsController.RepriceRequest(Since, Until, DryRun: true), Ct);

        Assert.Equal(expected, ((IStatusCodeActionResult)result).StatusCode);
    }

    [Fact]
    public void RepricingIsPostedToItsOwnRouteBesideTheRollups()
    {
        var route = typeof(UsageRollupsController).GetMethod(nameof(UsageRollupsController.Reprice))!.GetCustomAttribute<HttpPostAttribute>();

        Assert.Equal("~/api/admin/analytics/usage/reprice", route!.Template);
    }
}
