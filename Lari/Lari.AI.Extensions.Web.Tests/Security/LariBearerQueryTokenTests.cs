using System.Text.Encodings.Web;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class LariBearerQueryTokenTests
{
    [Theory]
    [InlineData("/hubs/lari/runs", true)]
    [InlineData("/hubs/lari/fraud/dashboard", true)]
    [InlineData("/api/lari/sessions", false)]
    [InlineData("/hubs/larix", false)]
    public async Task TheQueryTokenIsReadOnlyOnTheHubs(string path, bool accepted)
    {
        var authentication = new Mock<ILariAuthenticationService>();
        authentication
            .Setup(service => service.GetAccessProfileAsync("query-token", It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<UserAccessProfile?>(new UserAccessProfile(
                "user-1", "tenant-1", "user@example.test", "User", [], [], true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)));
        var options = new Mock<IOptionsMonitor<AuthenticationSchemeOptions>>();
        options.Setup(monitor => monitor.Get(It.IsAny<string>())).Returns(new AuthenticationSchemeOptions());
        var handler = new LariBearerAuthenticationHandler(options.Object, NullLoggerFactory.Instance, UrlEncoder.Default, authentication.Object);
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.QueryString = new QueryString("?access_token=query-token");
        await handler.InitializeAsync(
            new AuthenticationScheme(LariBearerAuthenticationHandler.SchemeName, null, typeof(LariBearerAuthenticationHandler)), context);

        var result = await handler.AuthenticateAsync();

        Assert.Equal(accepted, result.Succeeded);
    }
}
