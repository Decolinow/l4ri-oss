using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using System.Reflection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class AdminControllerContractTests
{
    [Fact]
    public void AdminControllerKeepsRoutePrefixAndGatesEveryActionByAPermission()
    {
        // No role gate on the class: every action names the permission it needs (the fallback policy still requires sign-in).
        Assert.Null(typeof(AdminController).GetCustomAttribute<AuthorizeAttribute>(inherit: true)?.Roles);
        var ungated = typeof(AdminController)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(method => method.GetCustomAttributes<HttpMethodAttribute>().Any())
            .Where(method => method.GetCustomAttributes<AuthorizeAttribute>().All(attribute => string.IsNullOrWhiteSpace(attribute.Policy))
                && method.GetCustomAttribute<AllowAnonymousAttribute>() is null)
            .Select(method => method.Name)
            .ToArray();
        Assert.Empty(ungated);
        var route = typeof(AdminController)
            .GetCustomAttribute<RouteAttribute>(inherit: true);
        Assert.Equal("api/admin", route?.Template);
    }
}
