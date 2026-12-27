using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.BackgroundActions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using System.Security.Claims;
using System.Text.Json;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Utilities.Domain;

public sealed class BackgroundApprovalsArgumentsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 4, 1, 10, 0, 0, TimeSpan.Zero);

    private static BackgroundAction Action(string tenant, string user, string json, BackgroundActionStatus status = BackgroundActionStatus.PendingApproval, string tool = "save_template")
        => new(BackgroundActionId.New(), tenant, user, Guid.NewGuid(), Guid.NewGuid(), "call", tool, ToolRisk.Write, status, Now, Now.AddDays(7), "key")
        {
            ProtectedArguments = json,
            ArgumentsSummary = SensitiveText.SummarizeArguments(json) ?? string.Empty,
            RequiresApproval = true
        };

    private static BackgroundApprovalsController Controller(BackgroundAction? stored, string tenant, string user, bool admin = false, bool hide = false, bool resolves = true)
    {
        var service = new Mock<IBackgroundActionService>();
        service.Setup(s => s.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string t, string id, CancellationToken _) => stored is not null && stored.TenantId == t && stored.Id == id ? stored : null);
        service.Setup(s => s.ListAsync(It.IsAny<BackgroundActionQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored is null ? [] : new List<BackgroundAction> { stored });
        var registry = new Mock<IToolRegistry>();
        registry.Setup(r => r.GetDescriptorAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(resolves ? new ToolDescriptor("save_template", "d", []) { Risk = ToolRisk.Write, RequiresApproval = true, HideApprovalArguments = hide } : null);
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user), new(LariClaimTypes.TenantId, tenant) };
        if (admin) claims.AddRange(TestAccess.Administrator());
        return new BackgroundApprovalsController(service.Object, registry.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) }
            }
        };
    }

    private static JsonElement Body(IActionResult result)
        => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private const string Json = """{"name":"Launch","password":"hunter2-value","body":"hello"}""";

    [Fact]
    public async Task PendingAction_ShowsTheRedactedArguments_InTheListAndOnTheOneAction()
    {
        var action = Action("t1", "u1", Json);
        var controller = Controller(action, "t1", "u1");

        var list = Body(await controller.List("pending", null, null, null, 25, 0, Ct));
        var one = Body(await controller.Get(action.Id, Ct));

        foreach (var item in new[] { list.GetProperty("items")[0], one.GetProperty("action") })
        {
            Assert.Equal("Launch", item.GetProperty("arguments").GetProperty("name").GetString());
            Assert.Equal(SensitiveText.Mask, item.GetProperty("arguments").GetProperty("password").GetString());
            Assert.DoesNotContain("hunter2-value", item.GetRawText());
            Assert.False(item.GetProperty("argumentsTruncated").GetBoolean());
            Assert.False(string.IsNullOrEmpty(item.GetProperty("argumentsSummary").GetString()));
        }
    }

    [Fact]
    public async Task AnActionThatIsNoLongerPending_ShowsNoArguments()
    {
        var action = Action("t1", "u1", Json, BackgroundActionStatus.Approved);

        var one = Body(await Controller(action, "t1", "u1").Get(action.Id, Ct));

        Assert.Equal(JsonValueKind.Null, one.GetProperty("action").GetProperty("arguments").ValueKind);
    }

    [Fact]
    public async Task AToolThatHidesItsArguments_OrNoLongerResolves_ShowsOnlyTheSummary()
    {
        var action = Action("t1", "u1", Json);

        var hidden = Body(await Controller(action, "t1", "u1", hide: true).Get(action.Id, Ct));
        var gone = Body(await Controller(action, "t1", "u1", resolves: false).Get(action.Id, Ct));

        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("action").GetProperty("arguments").ValueKind);
        Assert.Equal(JsonValueKind.Null, gone.GetProperty("action").GetProperty("arguments").ValueKind);
        Assert.False(string.IsNullOrEmpty(hidden.GetProperty("action").GetProperty("argumentsSummary").GetString()));
    }

    [Fact]
    public async Task AnotherTenantsOrAnotherUsersAction_IsNotFound_SoItsArgumentsAreNeverReturned()
    {
        var action = Action("t1", "u1", Json);

        Assert.IsType<NotFoundResult>(await Controller(action, "t2", "admin", admin: true).Get(action.Id, Ct));
        Assert.IsType<NotFoundResult>(await Controller(action, "t1", "u2").Get(action.Id, Ct));
        Assert.IsType<OkObjectResult>(await Controller(action, "t1", "admin", admin: true).Get(action.Id, Ct));
    }
}
