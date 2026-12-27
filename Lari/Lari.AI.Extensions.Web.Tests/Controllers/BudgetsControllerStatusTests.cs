using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary><c>GET /api/lari/budgets/status</c>: the optional <c>agentId</c> brings in the budgets scoped to that agent.</summary>
public sealed class BudgetsControllerStatusTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BudgetsController CreateController(Mock<IBudgetService> budgets)
    {
        var controller = new BudgetsController(budgets.Object);
        var identity = new ClaimsIdentity(
            [new Claim(LariClaimTypes.TenantId, "tenant-a"), new Claim(ClaimTypes.NameIdentifier, "user-1")], "test");
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
        return controller;
    }

    private static BudgetStatus Status() => new(new LariBudget(Guid.NewGuid(), "tenant-a", Limit: 100), 10, false);

    [Fact]
    public async Task Status_WithoutAnAgentId_ReadsTheTenantAndUserBudgetsOnly()
    {
        var budgets = new Mock<IBudgetService>();
        budgets.Setup(service => service.GetStatusAsync("tenant-a", "user-1", null, It.IsAny<CancellationToken>())).ReturnsAsync(Status());

        var result = await CreateController(budgets).Status(null, Ct);

        Assert.IsType<OkObjectResult>(result);
        budgets.Verify(service => service.GetStatusAsync("tenant-a", "user-1", null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Status_WithAnAgentId_PassesTheNormalizedAgentIdSoAgentBudgetsApply()
    {
        var agentId = Guid.NewGuid();
        var budgets = new Mock<IBudgetService>();
        budgets
            .Setup(service => service.GetStatusAsync("tenant-a", "user-1", agentId.ToString(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Status());

        var result = await CreateController(budgets).Status(agentId.ToString("N").ToUpperInvariant(), Ct);

        Assert.IsType<OkObjectResult>(result);
        budgets.Verify(service => service.GetStatusAsync("tenant-a", "user-1", agentId.ToString(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Status_WithAnAgentIdThatIsNotAGuid_IsABadRequest()
    {
        var budgets = new Mock<IBudgetService>();

        var result = await CreateController(budgets).Status("not-an-agent", Ct);

        Assert.IsType<BadRequestObjectResult>(result);
        budgets.Verify(service => service.GetStatusAsync(
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Status_OfASharedBudget_WithoutUsageRead_HidesTheAmounts()
    {
        var budgets = new Mock<IBudgetService>();
        budgets.Setup(service => service.GetStatusAsync("tenant-a", "user-1", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BudgetStatus(new LariBudget(Guid.NewGuid(), "tenant-a", Limit: 1000), 857.3m, false));

        var result = Assert.IsType<OkObjectResult>(await CreateController(budgets).Status(null, Ct));
        var json = System.Text.Json.JsonSerializer.Serialize(result.Value);

        Assert.DoesNotContain("857", json);
        Assert.DoesNotContain("1000", json);
        Assert.Contains("\"usagePercentage\":0.85", json);
    }

    [Fact]
    public async Task Status_OfTheCallersOwnBudget_KeepsTheAmounts()
    {
        var budgets = new Mock<IBudgetService>();
        var own = new BudgetStatus(new LariBudget(Guid.NewGuid(), "tenant-a", "user-1", Limit: 100), 85, false);
        budgets.Setup(service => service.GetStatusAsync("tenant-a", "user-1", null, It.IsAny<CancellationToken>())).ReturnsAsync(own);

        var result = Assert.IsType<OkObjectResult>(await CreateController(budgets).Status(null, Ct));

        Assert.Same(own, result.Value);
    }
}
