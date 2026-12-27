using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Integrations.Application;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Lari.AI.Runtime.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>Who may call a managed tool: nothing chosen means <c>lari.tools.execute</c>, opening it takes an explicit empty list.</summary>
public sealed class IntegrationsAdminToolPermissionTests
{
    private const string Tenant = "tenant-a";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(null, false)]
    [InlineData("null", false)]
    [InlineData("[]", true)]
    public async Task ApiTool_IsOpenToEveryCallerOnlyWithAnExplicitEmptyList(string? permissions, bool open)
    {
        var (controller, catalog, _) = Create();

        var created = Assert.IsType<CreatedAtActionResult>(await controller.CreateApiTool(Request(permissions), Ct));

        var tool = Assert.IsType<ApiToolRecord>(created.Value);
        Assert.Equal(open, tool.NoPermissionRequired);
        Assert.Equal(open ? [] : [LariPermissions.ToolsExecute], tool.RequiredPermissions);
        // What a run is authorized against.
        var descriptor = await new ManagedToolRegistry(catalog).GetDescriptorAsync(tool.ExposedName, Tenant, Ct);
        Assert.Equal(tool.RequiredPermissions, descriptor!.RequiredPermissions);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""["lari.tools.privileged"]""")]
    public async Task UpdateApiTool_WithoutAPermissionList_KeepsTheStoredChoice(string permissions)
    {
        var (controller, _, _) = Create();
        var created = Assert.IsType<CreatedAtActionResult>(await controller.CreateApiTool(Request(permissions), Ct));
        var before = Assert.IsType<ApiToolRecord>(created.Value);

        var updated = Assert.IsType<OkObjectResult>(await controller.UpdateApiTool(before.Id, Request(null), Ct));

        var after = Assert.IsType<ApiToolRecord>(updated.Value);
        Assert.Equal(before.RequiredPermissions, after.RequiredPermissions);
        Assert.Equal(before.NoPermissionRequired, after.NoPermissionRequired);
    }

    [Theory]
    [InlineData(null, "Developer")]
    [InlineData("null", "Developer")]
    [InlineData("[]", null)]
    [InlineData("""["Administrator"]""", "Administrator")]
    public async Task UpdateApiTool_ChangesTheRolesOnlyWhenTheyAreSent(string? roles, string? expected)
    {
        var (controller, _, _) = Create();
        var created = Assert.IsType<CreatedAtActionResult>(
            await controller.CreateApiTool(Request(null, """["Developer"]"""), Ct));
        var before = Assert.IsType<ApiToolRecord>(created.Value);

        var updated = Assert.IsType<OkObjectResult>(await controller.UpdateApiTool(before.Id, Request(null, roles), Ct));

        var after = Assert.IsType<ApiToolRecord>(updated.Value);
        Assert.Equal(expected is null ? [] : [expected], after.RequiredRoles);
    }

    [Theory]
    [InlineData(null, "Developer")]
    [InlineData("", null)]
    [InlineData("Administrator", "Administrator")]
    public async Task UpdateMcpTool_ChangesTheRolesOnlyWhenTheyAreSent(string? role, string? expected)
    {
        var (_, catalog, management) = Create();
        var server = await management.CreateMcpServerAsync(
            Tenant, new SaveMcpServerCommand("Files", "mcp-server", null, null, true), Ct);
        var mcp = new ManagedMcpTool("read", "mcp_files_read_1", "Reads.", "{}", [], true, ToolRisk.ReadOnly, false, ["Developer"], []);
        await catalog.UpsertMcpServerAsync(server with { Tools = [mcp], Status = "Ready" }, Ct);
        IReadOnlyList<string>? roles = role is null ? null : role.Length == 0 ? [] : [role];

        var updated = await management.UpdateMcpToolAsync(
            server.Id, mcp.ExposedName, Tenant, new UpdateManagedMcpToolCommand(true, ToolRisk.ReadOnly, false, roles, null), Ct);

        Assert.Equal(expected is null ? [] : [expected], Assert.Single(updated!.Tools).RequiredRoles);
    }

    [Fact]
    public async Task ToolsStoredWithAnEmptyList_ReadAsRequiringToolExecution()
    {
        var (controller, catalog, management) = Create();
        var created = Assert.IsType<CreatedAtActionResult>(await controller.CreateApiTool(Request(null), Ct));
        // The stored shape of a tool saved before the default existed: an empty list and no marker.
        var json = JsonSerializer.SerializeToNode(Assert.IsType<ApiToolRecord>(created.Value))!.AsObject();
        json["RequiredPermissions"] = new JsonArray();
        Assert.True(json.Remove("NoPermissionRequired"));
        await catalog.UpsertApiToolAsync(json.Deserialize<ApiToolRecord>()!, Ct);
        var server = await management.CreateMcpServerAsync(
            Tenant, new SaveMcpServerCommand("Files", "mcp-server", null, null, true), Ct);
        var mcp = new ManagedMcpTool("read", "mcp_files_read_1", "Reads.", "{}", [], true, ToolRisk.ReadOnly, false, [], []);
        await catalog.UpsertMcpServerAsync(server with { Tools = [mcp], Status = "Ready" }, Ct);
        var registry = new ManagedToolRegistry(catalog);

        var descriptors = await registry.ListAsync(new ToolQuery(), Tenant, Ct);

        Assert.Equal(2, descriptors.Count);
        Assert.All(descriptors, descriptor => Assert.Equal([LariPermissions.ToolsExecute], descriptor.RequiredPermissions));
    }

    private static (IntegrationsAdminController Controller, InMemoryIntegrationCatalogStore Catalog, DefaultIntegrationManagementService Service) Create()
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var management = new DefaultIntegrationManagementService(catalog);
        var controller = new IntegrationsAdminController(catalog, management, new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient())))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, Tenant)], "test"))
                }
            }
        };
        return (controller, catalog, management);
    }

    // The body as a client sends it: null here leaves the property out.
    private static SaveApiToolRequest Request(string? requiredPermissions, string? requiredRoles = null)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        var property = (requiredPermissions is null ? string.Empty : ",\"requiredPermissions\":" + requiredPermissions)
            + (requiredRoles is null ? string.Empty : ",\"requiredRoles\":" + requiredRoles);
        return JsonSerializer.Deserialize<SaveApiToolRequest>(
            """{"name":"Lookup","description":"d","httpMethod":"GET","endpointTemplate":"https://api.example.com/","isEnabled":true,"risk":"ReadOnly","requiresApproval":false,"timeoutSeconds":30"""
            + property + "}", options)!;
    }
}
