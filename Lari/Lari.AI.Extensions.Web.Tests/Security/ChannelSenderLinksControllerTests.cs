using System.Reflection;
using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.ChannelApprovals;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.ChannelApprovals;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class ChannelSenderLinksControllerTests
{
    [Fact]
    public void LinkingIdentities_NeedsTheUserAdministrationPermission()
        => Assert.Equal(
            LariPermissions.ProfilesManage,
            typeof(ChannelSenderLinksController).GetCustomAttribute<AuthorizeAttribute>()!.Policy);

    [Fact]
    public async Task ALinkIsCreatedOnceRevokedAndAudited()
    {
        var token = TestContext.Current.CancellationToken;
        var audit = new InMemorySecurityAuditStore();
        var controller = Create(new InMemoryChannelSenderLinkStore(), audit, "user-1");
        var request = new CreateChannelSenderLinkRequest("Telegram", "account", "+5511999990000", "user-1");

        var created = Assert.IsType<CreatedResult>(await controller.Create(request, token));
        Assert.IsType<ConflictObjectResult>(await controller.Create(request, token));
        var link = Assert.IsType<ChannelSenderLink>(created.Value);
        Assert.Equal(("telegram", "5511999990000", "admin-1"), (link.Channel, link.SenderId, link.CreatedBy));
        Assert.IsType<NoContentResult>(await controller.Revoke(link.Id, token));
        Assert.IsType<NotFoundResult>(await controller.Revoke(link.Id, token));

        var entries = await audit.ListAsync("tenant-1", null, 10, token);
        Assert.Contains(entries, entry => entry.Action == SecurityAuditAction.ChannelSenderLinked);
        Assert.Contains(entries, entry => entry.Action == SecurityAuditAction.ChannelSenderRevoked);
        Assert.DoesNotContain(entries, entry => entry.Detail!.Contains("5511999990000"));
    }

    [Fact]
    public async Task AUserWithoutAccessToTheTenant_CannotBeLinked()
    {
        var controller = Create(new InMemoryChannelSenderLinkStore(), new InMemorySecurityAuditStore(), "user-1");

        var result = await controller.Create(
            new CreateChannelSenderLinkRequest("whatsapp", "account", "5511999990000", "stranger"), TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task ANumberThatNeedsProof_IsNotLinkedWithoutVerification()
    {
        var links = new InMemoryChannelSenderLinkStore();
        var controller = Create(links, new InMemorySecurityAuditStore(), "user-1");

        var result = await controller.Create(
            new CreateChannelSenderLinkRequest("whatsapp", "account", "5511999990000", "user-1"), TestContext.Current.CancellationToken);

        Assert.Equal(503, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Empty(await links.ListAsync("tenant-1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ANumberThatNeedsProof_SaysWhetherItIsInvalidOrWhoHasIt()
    {
        var token = TestContext.Current.CancellationToken;
        var links = new InMemoryChannelSenderLinkStore();
        await links.TryAddAsync(Link("user-1", "5511999990000"), token);
        var access = new Mock<IEffectiveAccessResolver>();
        access.Setup(resolver => resolver.ResolveAsync("tenant-1", "user-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EffectiveAccess("user-1", "tenant-1", "u@example.test", "Ana", "ana", [], [], [], []));
        var controller = new ChannelSenderLinksController(links, access.Object, verification: Mock.Of<IChannelLinkVerification>())
        {
            ControllerContext = Create(links, new InMemorySecurityAuditStore(), "user-1").ControllerContext
        };

        var invalid = await controller.Create(new CreateChannelSenderLinkRequest("whatsapp", "account", "123", "user-1"), token);
        var taken = await controller.Create(
            new CreateChannelSenderLinkRequest("whatsapp", "account", "+55 11 99999-0000", "user-1"), token);

        Assert.IsType<BadRequestObjectResult>(invalid);
        Assert.Contains("linked to Ana.", Assert.IsType<ConflictObjectResult>(taken).Value!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AUserSeesAndLeavesOnlyTheirOwnLinks_WithTheNumberMasked()
    {
        var token = TestContext.Current.CancellationToken;
        var links = new InMemoryChannelSenderLinkStore();
        var mine = Link("admin-1", "5511999994321");
        var theirs = Link("user-1", "5511999990000");
        await links.TryAddAsync(mine, token);
        await links.TryAddAsync(theirs, token);
        var controller = new MeChannelLinksController(links)
        {
            ControllerContext = Create(links, new InMemorySecurityAuditStore(), "user-1").ControllerContext
        };

        var listed = Assert.IsType<OkObjectResult>(await controller.List(token));

        Assert.Equal("+55 11 •••• 4321", Assert.Single(Assert.IsType<MyChannelLink[]>(listed.Value)).MaskedNumber);
        Assert.IsType<NotFoundResult>(await controller.Leave(theirs.Id, token));
        Assert.IsType<NoContentResult>(await controller.Leave(mine.Id, token));
    }

    private static Lari.AI.Core.ChannelApprovals.ChannelSenderLink Link(string userId, string number) => new()
    {
        Id = Guid.CreateVersion7(), TenantId = "tenant-1", Channel = "whatsapp", ChannelAccountId = "account",
        SenderId = number, UserId = userId, CreatedBy = "admin-1", CreatedAt = DateTimeOffset.UtcNow
    };

    private static ChannelSenderLinksController Create(
        InMemoryChannelSenderLinkStore links, InMemorySecurityAuditStore audit, string knownUser)
    {
        var access = new Mock<IEffectiveAccessResolver>();
        access.Setup(resolver => resolver.ResolveAsync("tenant-1", knownUser, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EffectiveAccess(knownUser, "tenant-1", "u@example.test", "U", "u", [], [], [], []));
        return new ChannelSenderLinksController(links, access.Object, audit)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(LariClaimTypes.TenantId, "tenant-1"),
                        new Claim(ClaimTypes.NameIdentifier, "admin-1")
                    ], "test"))
                }
            }
        };
    }
}
