using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using System.Reflection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class ApiControllerAuthorizationContractTests
{
    private static readonly Type[] ControllerTypes = typeof(AdminController).Assembly
        .GetTypes()
        .Where(type => !type.IsAbstract && typeof(ControllerBase).IsAssignableFrom(type))
        .ToArray();

    [Fact]
    public void EveryHttpActionDeclaresAuthorizationOrExplicitAnonymousAccess()
    {
        var actions = ControllerTypes
            .SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(method => method.GetCustomAttributes<HttpMethodAttribute>(inherit: true).Any())
                .Select(method => (Controller: type, Method: method)))
            .ToArray();

        Assert.NotEmpty(actions);

        var missingAuthorization = actions
            .Where(action =>
                !action.Controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Any()
                && !action.Method.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Any()
                && !action.Controller.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true).Any()
                && !action.Method.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true).Any())
            .Select(action => $"{action.Controller.Name}.{action.Method.Name}")
            .ToArray();

        Assert.Empty(missingAuthorization);
    }

    [Fact]
    public void EveryAdminRouteNamesThePermissionItNeedsAndNoControllerGatesByRole()
    {
        var violations = new List<string>();
        foreach (var type in ControllerTypes)
        {
            var roleGates = type.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
                .Concat(type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                    .SelectMany(method => method.GetCustomAttributes<AuthorizeAttribute>(inherit: true)))
                .Where(attribute => !string.IsNullOrWhiteSpace(attribute.Roles));
            violations.AddRange(roleGates.Select(_ => $"{type.Name} gates by role"));

            if (type.GetCustomAttribute<RouteAttribute>(inherit: true)?.Template
                    ?.StartsWith("api/admin", StringComparison.OrdinalIgnoreCase) != true)
            {
                continue;
            }

            var classPolicy = type.GetCustomAttribute<AuthorizeAttribute>(inherit: true)?.Policy;
            foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                         .Where(method => method.GetCustomAttributes<HttpMethodAttribute>().Any()))
            {
                var policy = method.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Select(attribute => attribute.Policy)
                    .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? classPolicy;
                if (string.IsNullOrWhiteSpace(policy))
                {
                    violations.Add($"{type.Name}.{method.Name} has no policy");
                }
            }
        }

        Assert.Empty(violations);
    }
}
