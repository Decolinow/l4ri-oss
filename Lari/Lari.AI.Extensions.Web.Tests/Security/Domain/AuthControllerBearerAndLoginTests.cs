using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security.Domain;

/// <summary>Bearer token parsing on logout and the answer of login when no session and no challenge exist.</summary>
public sealed class AuthControllerBearerAndLoginTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AuthController Create(ILariAuthenticationService authentication, string? authorization)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(LariClaimTypes.TenantId, "default"), new Claim(ClaimTypes.NameIdentifier, "u1")], "test"))
        };
        if (authorization is not null) http.Request.Headers.Authorization = authorization;
        return new AuthController(
            authentication,
            new InMemoryUserAccessStore(),
            new InMemorySystemSettingsStore(),
            new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    [Theory]
    [InlineData("Bearer abc123", "abc123")]
    [InlineData("bearer   abc123  ", "abc123")]
    public async Task Logout_SignsOutTheTokenOfTheBearerScheme(string header, string expected)
    {
        var auth = new Mock<ILariAuthenticationService>();

        var result = await Create(auth.Object, header).Logout(Ct);

        Assert.IsType<NoContentResult>(result);
        auth.Verify(a => a.SignOutAsync(expected, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("Basic Bearer abc")]
    [InlineData("Token xBearer abc")]
    [InlineData("Bearer ")]
    [InlineData("")]
    public async Task Logout_IgnoresAHeaderThatIsNotTheBearerScheme(string header)
    {
        var auth = new Mock<ILariAuthenticationService>();

        var result = await Create(auth.Object, header).Logout(Ct);

        Assert.IsType<NoContentResult>(result);
        auth.Verify(a => a.SignOutAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Login_WithoutSessionAndWithoutChallenge_Answers401()
    {
        var auth = new Mock<ILariAuthenticationService>();
        auth.Setup(a => a.AuthenticateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult<LoginOutcome?>(new LoginOutcome(null, null)));

        var result = await Create(auth.Object, null).Login(new LoginRequest("default", null, null, "admin", "pw"), Ct);

        Assert.IsType<UnauthorizedObjectResult>(result);
    }
}
