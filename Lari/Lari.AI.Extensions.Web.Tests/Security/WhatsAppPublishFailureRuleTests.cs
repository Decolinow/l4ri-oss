using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class WhatsAppPublishFailureRuleTests
{
    [Fact]
    public async Task TheNoticeSwitchedOffIsSavedAndReadBack()
    {
        WhatsAppRules current = new() { TenantId = "tenant-1" };
        var service = new Mock<IWhatsAppRulesService>();
        service.Setup(value => value.GetAsync("tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new WhatsAppRulesState(current, [], new WhatsAppMonthSpend(0, 0, 50, "BRL", 0)));
        service.Setup(value => value.SaveAsync(It.IsAny<WhatsAppRules>(), It.IsAny<CancellationToken>()))
            .Callback<WhatsAppRules, CancellationToken>((rules, _) => current = rules)
            .Returns(ValueTask.CompletedTask);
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
        var body = new WhatsAppRulesBody(true, 60, [], true, true, true, true, false, 18, 22, 7, 50m, 80, 1000, 0.04m, 0.04m, 0.04m, 0.35m, 20, 300,
            NotifyPublishFailures: false);

        var result = await controller.Save(body, TestContext.Current.CancellationToken);

        Assert.False(current.NotifyPublishFailures);
        var view = Assert.IsType<WhatsAppRulesView>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.False(view.Rules.NotifyPublishFailures);
    }

    [Fact]
    public void ABodyWithoutTheSettingKeepsTheNoticeOn()
    {
        var body = JsonSerializer.Deserialize<WhatsAppRulesBody>("{}", JsonSerializerOptions.Web);

        Assert.True(body!.NotifyPublishFailures);
    }
}
