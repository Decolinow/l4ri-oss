using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.BackgroundActions.Domain;
using Lari.AI.Runtime.BackgroundActions;
using Lari.AI.Runtime.Memory.Infrastructure.InMemory;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>A list asked to skip more than the limit is refused before any store is read.</summary>
public sealed class OffsetLimitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ControllerContext Context()
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "boss"), new(LariClaimTypes.TenantId, "t") };
        claims.AddRange(TestAccess.Administrator());
        return new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) } };
    }

    private static ApprovalsInboxController Inbox()
        => new(new InMemoryRunStore(), Mock.Of<IAgentRegistry>(), null, null, null, new InMemorySecurityAuditStore()) { ControllerContext = Context() };

    [Theory]
    [InlineData(10_000, false)]
    [InlineData(10_001, true)]
    [InlineData(int.MaxValue, true)]
    public async Task ThePendingAndHistoryListsOfTheInboxCapTheOffset(int offset, bool refused)
    {
        var pending = await Inbox().Pending(null, null, null, 25, offset, Ct);
        var history = await Inbox().History(null, null, null, null, null, null, 25, offset, Ct);

        Assert.Equal(refused, pending is BadRequestObjectResult);
        Assert.Equal(refused, history is BadRequestObjectResult);
    }

    [Theory]
    [InlineData(10_000, false)]
    [InlineData(10_001, true)]
    public async Task TheBackgroundApprovalListCapsTheOffset(int offset, bool refused)
    {
        var service = new Mock<IBackgroundActionService>();
        service.Setup(s => s.ListAsync(It.IsAny<BackgroundActionQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var controller = new BackgroundApprovalsController(service.Object, Mock.Of<IToolRegistry>()) { ControllerContext = Context() };

        var result = await controller.List(null, null, null, null, 25, offset, Ct);

        Assert.Equal(refused, result is BadRequestObjectResult);
        if (refused) service.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(10_000, false)]
    [InlineData(10_001, true)]
    public async Task TheMemoryBrowserCapsTheOffset(int offset, bool refused)
    {
        var controller = new UserMemoriesController(null, new InMemoryMemoryAuditStore(), new InMemorySecurityAuditStore()) { ControllerContext = Context() };

        var result = await controller.Browse(null, null, null, null, null, null, null, null, null, 25, offset, Ct);

        Assert.Equal(refused, result is BadRequestObjectResult);
    }
}
