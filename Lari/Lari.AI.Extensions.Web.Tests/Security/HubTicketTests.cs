using System.Security.Claims;
using System.Text.Encodings.Web;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class HubTicketTests
{
    private readonly InMemoryExternalSignInCodeStore _codes = new();

    [Fact]
    public async Task ATicketOpensOneConnectionAsTheCaller()
    {
        var ticket = await IssueAsync();

        var first = await AuthenticateAsync("/hubs/lari/runs", ticket);
        var second = await AuthenticateAsync("/hubs/lari/runs", ticket);

        Assert.True(first.Succeeded);
        Assert.Equal("user-1", first.Principal!.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal("tenant-1", first.Principal!.FindFirstValue(LariClaimTypes.TenantId));
        Assert.False(second.Succeeded);
    }

    [Fact]
    public async Task AnExpiredTicketIsRefused()
    {
        const string ticket = "lhub_expired";
        await _codes.SetAsync(new ExternalSignInCode(
            HubTickets.StoreKey(ticket), "tenant-1", "user-1", DateTimeOffset.UtcNow.AddSeconds(-1)), TestContext.Current.CancellationToken);

        Assert.False((await AuthenticateAsync("/hubs/lari/runs", ticket)).Succeeded);
    }

    [Fact]
    public async Task ATicketIsNotAcceptedOutsideTheHubs()
    {
        var ticket = await IssueAsync();

        Assert.False((await AuthenticateAsync("/api/lari/sessions", ticket)).Succeeded);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("false", false)]
    public async Task TheSessionTokenInTheQueryFollowsTheOption(string? setting, bool accepted)
    {
        var result = await AuthenticateAsync("/hubs/lari/runs", "session-token", setting);

        Assert.Equal(accepted, result.Succeeded);
    }

    private async Task<string> IssueAsync()
    {
        var controller = new HubTicketController(_codes)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(LariClaimTypes.TenantId, "tenant-1"), new Claim(ClaimTypes.NameIdentifier, "user-1")], "LariBearer"))
                }
            }
        };

        var view = Assert.IsType<HubTicketView>(Assert.IsType<OkObjectResult>(await controller.Issue(CancellationToken.None)).Value);
        Assert.True(view.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(30));
        return view.Ticket;
    }

    private async Task<AuthenticateResult> AuthenticateAsync(string path, string token, string? allowQueryToken = null)
    {
        var authentication = new Mock<ILariAuthenticationService>();
        authentication
            .Setup(service => service.GetAccessProfileAsync("session-token", It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<UserAccessProfile?>(new UserAccessProfile(
                "user-1", "tenant-1", "user@example.test", "User", [], [], true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)));
        var access = new Mock<IEffectiveAccessResolver>();
        access
            .Setup(resolver => resolver.ResolveAsync("tenant-1", "user-1", It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<EffectiveAccess?>(new EffectiveAccess(
                "user-1", "tenant-1", "user@example.test", "User", "user", [], [], [], [])));
        var options = new Mock<IOptionsMonitor<AuthenticationSchemeOptions>>();
        options.Setup(monitor => monitor.Get(It.IsAny<string>())).Returns(new AuthenticationSchemeOptions());
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [LariBearerAuthenticationHandler.AllowQueryTokenKey] = allowQueryToken })
            .Build();
        var handler = new LariBearerAuthenticationHandler(
            options.Object, NullLoggerFactory.Instance, UrlEncoder.Default, authentication.Object, null, _codes, access.Object, configuration);
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.QueryString = new QueryString("?access_token=" + Uri.EscapeDataString(token));
        await handler.InitializeAsync(
            new AuthenticationScheme(LariBearerAuthenticationHandler.SchemeName, null, typeof(LariBearerAuthenticationHandler)), context);

        return await handler.AuthenticateAsync();
    }
}
