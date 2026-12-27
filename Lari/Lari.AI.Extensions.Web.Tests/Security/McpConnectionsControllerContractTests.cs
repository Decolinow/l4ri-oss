using Xunit;
using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class McpConnectionsControllerContractTests
{
    [Fact]
    public void IsOpenToAnySignedInUserOfTheTenant_WithASession()
    {
        var type = typeof(McpConnectionsController);
        var authorize = Assert.Single(type.GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>(), a => a.GetType() == typeof(AuthorizeAttribute));

        Assert.Null(authorize.Policy);
        Assert.NotEmpty(type.GetCustomAttributes(typeof(RequireTenantClaimAttribute), false));
        Assert.NotEmpty(type.GetCustomAttributes(typeof(DenyPersonalTokenAttribute), false));
    }

    [Fact]
    public void NoActionTakesATenantOrAUserFromTheRequest()
    {
        var parameters = typeof(McpConnectionsController).GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly)
            .SelectMany(method => method.GetParameters())
            .Select(parameter => parameter.Name)
            .ToArray();

        Assert.DoesNotContain("tenantId", parameters);
        Assert.DoesNotContain("userId", parameters);
    }

    [Fact]
    public async Task WithoutTheOAuthService_TheListIsEmptyAndTheOtherRoutesAreNotFound()
    {
        var controller = new McpConnectionsController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(LariClaimTypes.TenantId, "tenant-a"), new Claim(ClaimTypes.NameIdentifier, "alice")], "test"))
                }
            }
        };

        Assert.Empty(Assert.IsType<object[]>(Assert.IsType<OkObjectResult>(await controller.List(TestContext.Current.CancellationToken)).Value));
        Assert.IsType<NotFoundResult>(await controller.Authorize(Guid.NewGuid(), TestContext.Current.CancellationToken));
    }
}
