using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Authentication;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Identity.Authentication;
using Lari.AI.Runtime.Identity.Infrastructure.InMemory;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security.Domain;

/// <summary>PATCH /api/auth/me and POST /api/auth/me/password: status codes and the host without support.</summary>
public sealed class AuthControllerAccountTests
{
    private const string Tenant = "tenant-1";
    private const string Password = "OldPass!12345";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AuthController Create(ILariAuthenticationService authentication, string? userId)
    {
        var claims = new List<Claim> { new(LariClaimTypes.TenantId, Tenant) };
        if (userId is not null) claims.Add(new Claim(ClaimTypes.NameIdentifier, userId));
        return new AuthController(
            authentication,
            new InMemoryUserAccessStore(),
            new InMemorySystemSettingsStore(),
            new ConfigurationBuilder().Build())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))
                }
            }
        };
    }

    private static async Task<(AuthController Controller, string UserId)> CreateRealAsync()
    {
        var service = new PasswordAuthenticationService(new InMemoryUserAccessStore(), new InMemoryAuthenticationSessionStore());
        var user = await service.RegisterAsync(new RegisterUserCommand(Tenant, "ana@example.com", "Ana", Password), cancellationToken: Ct);
        return (Create(service, user.UserId), user.UserId);
    }

    [Fact]
    public async Task UpdateMe_ValidName_ReturnsOk()
    {
        var (controller, _) = await CreateRealAsync();

        var result = await controller.UpdateMe(new UpdateProfileRequest("Ana Souza"), Ct);

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task UpdateMe_InvalidName_ReturnsBadRequest()
    {
        var (controller, _) = await CreateRealAsync();

        Assert.IsType<BadRequestObjectResult>(await controller.UpdateMe(new UpdateProfileRequest("  "), Ct));
    }

    [Fact]
    public async Task UpdateMe_WithoutIdentity_ReturnsUnauthorized()
    {
        var controller = Create(new Mock<ILariAuthenticationService>().Object, userId: null);

        Assert.IsType<UnauthorizedResult>(await controller.UpdateMe(new UpdateProfileRequest("Ana"), Ct));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ChangePassword_Success_ReturnsOkWithANewSession()
    {
        var (controller, _) = await CreateRealAsync();

        var result = await controller.ChangePassword(new ChangePasswordRequest(Password, "NewPass!67890"), Ct);

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task ChangePassword_WrongCurrent_Returns403WithACode()
    {
        var (controller, _) = await CreateRealAsync();

        var result = await controller.ChangePassword(new ChangePasswordRequest("nope", "NewPass!67890"), Ct);

        Assert.Equal(403, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task ChangePassword_PolicyViolation_Returns400()
    {
        var (controller, _) = await CreateRealAsync();

        var result = await controller.ChangePassword(new ChangePasswordRequest(Password, "short"), Ct);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task ChangePassword_HostWithoutSupport_Returns501()
    {
        var host = new Mock<ILariAuthenticationService> { CallBase = true };
        var controller = Create(host.Object, "user-1");

        var result = await controller.ChangePassword(new ChangePasswordRequest(Password, "NewPass!67890"), Ct);

        Assert.Equal(501, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task UpdateMe_HostWithoutSupport_Returns501()
    {
        var host = new Mock<ILariAuthenticationService> { CallBase = true };
        var controller = Create(host.Object, "user-1");

        var result = await controller.UpdateMe(new UpdateProfileRequest("Ana"), Ct);

        Assert.Equal(501, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public void ChangePasswordRequest_ToStringNeverPrintsThePasswords()
    {
        var text = new ChangePasswordRequest(Password, "NewPass!67890").ToString();

        Assert.DoesNotContain(Password, text);
        Assert.DoesNotContain("NewPass", text);
    }
}
