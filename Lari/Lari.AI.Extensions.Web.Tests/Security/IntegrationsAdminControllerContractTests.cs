using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using System.Reflection;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Security;

public sealed class IntegrationsAdminControllerContractTests
{
    [Fact]
    public void RequiresThePermissionAndKeepsTheRoutePrefix()
    {
        var authorization = typeof(IntegrationsAdminController)
            .GetCustomAttribute<AuthorizeAttribute>(inherit: true);
        var route = typeof(IntegrationsAdminController)
            .GetCustomAttribute<RouteAttribute>(inherit: true);

        Assert.Equal(LariPermissions.IntegrationsManage, authorization?.Policy);
        Assert.Null(authorization?.Roles);
        Assert.Equal("api/admin/integrations", route?.Template);
    }

    [Fact]
    public void KeepsAllApiToolAndMcpRoutes()
    {
        var routes = typeof(IntegrationsAdminController)
            .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .SelectMany(method => method.GetCustomAttributes<HttpMethodAttribute>())
            .Select(attribute => $"{attribute.HttpMethods.Single()} {attribute.Template}")
            .OrderBy(route => route, StringComparer.Ordinal)
            .ToArray();

        var expected = new[]
        {
            "DELETE api-tools/{toolId:guid}",
            "DELETE mcp-servers/{serverId:guid}",
            "GET api-tools",
            "GET mcp-servers",
            "GET mcp-servers/{serverId:guid}/oauth",
            "POST api-tools",
            "POST api-tools/{toolId:guid}/test",
            "POST mcp-servers",
            "POST mcp-servers/oauth/callback",
            "POST mcp-servers/{serverId:guid}/discover",
            "POST mcp-servers/{serverId:guid}/oauth/authorize",
            "POST mcp-servers/{serverId:guid}/oauth/callback",
            "POST mcp-servers/{serverId:guid}/oauth/disconnect",
            "POST mcp-servers/{serverId:guid}/oauth/preview",
            "PUT api-tools/{toolId:guid}",
            "PUT mcp-servers/{serverId:guid}",
            "PUT mcp-servers/{serverId:guid}/tools/{exposedToolName}"
        }.OrderBy(route => route, StringComparer.Ordinal);

        Assert.Equal(expected, routes);
    }
}