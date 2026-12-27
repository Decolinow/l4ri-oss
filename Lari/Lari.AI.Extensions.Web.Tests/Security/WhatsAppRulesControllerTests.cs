using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class WhatsAppRulesControllerTests
{
    [Theory]
    [InlineData("publish", "low")]
    [InlineData("publish", "medium")]
    [InlineData("unknown", "low")]
    public async Task AHighRiskOrUnknownToolIsNeverLowered(string tool, string choice)
    {
        var (controller, service) = Create();

        var result = await controller.Save(Body(new() { [tool] = choice }), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        service.Verify(value => value.SaveAsync(It.IsAny<WhatsAppRules>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheCeilingAndTheChoicesAreSaved()
    {
        var (controller, service) = Create();

        var result = await controller.Save(Body(new() { ["remind"] = "medium" }), TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        service.Verify(value => value.SaveAsync(
            It.Is<WhatsAppRules>(rules => rules.TenantId == "tenant-1" && rules.MonthlyCap == 75m
                && rules.ToolChoices["remind"] == WhatsAppApprovalChoice.Medium),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task AValueOutOfRangeIs400()
    {
        var (controller, _) = Create();

        var result = await controller.Save(Body([]) with { MessagesPerMinute = 0 }, TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Get_WithoutANoticeSender_SaysNoticesAreNotSent()
    {
        var (controller, _) = Create();

        var ok = Assert.IsType<OkObjectResult>(await controller.Get(TestContext.Current.CancellationToken));

        Assert.False(Assert.IsType<WhatsAppRulesView>(ok.Value).NoticesSent);
    }

    private static WhatsAppRulesBody Body(Dictionary<string, string> choices)
        => new(true, 60, choices, true, true, true, true, false, 18, 22, 7, 75m, 80, 1000, 0.04m, 0.04m, 0.04m, 0.35m, 20, 300);

    private static (WhatsAppRulesController, Mock<IWhatsAppRulesService>) Create()
    {
        var service = new Mock<IWhatsAppRulesService>();
        service.Setup(value => value.GetAsync("tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new WhatsAppRulesState(
                new WhatsAppRules { TenantId = "tenant-1" },
                [
                    new("remind", "Create a reminder", WhatsAppApprovalChoice.Low, Locked: false),
                    new("publish", "Publish a post", WhatsAppApprovalChoice.Console, Locked: true)
                ],
                new WhatsAppMonthSpend(0, 0, 50, "BRL", 0)));
        var controller = new WhatsAppRulesController(service.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(LariClaimTypes.TenantId, "tenant-1"), new Claim(ClaimTypes.NameIdentifier, "admin")], "test"))
                }
            }
        };
        return (controller, service);
    }
}
