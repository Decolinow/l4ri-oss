using Lari.AI.Runtime.Security;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Integrations.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Integrations.Application;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary>The activity label (<c>annotation</c>) of API tools and MCP tools through the admin API: request shape and clear 400s.</summary>
public sealed class IntegrationsAdminAnnotationTests
{
    private const string Tenant = "tenant-a";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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

    private static T Parse<T>(string json)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return JsonSerializer.Deserialize<T>(json, options)!;
    }

    private static SaveApiToolRequest ApiRequest(string? annotation)
        => new(
            "Lookup", "Looks up an item.", "GET", "https://api.example.com/items/{{value}}", null, "application/json", null,
            [new("value", "Item value", "string", true)], true, ToolRisk.ReadOnly, false, [], [], 30, Annotation: annotation);

    [Fact]
    public void Request_CarriesTheAnnotationToTheCommands()
    {
        var api = Parse<SaveApiToolRequest>(
            """{"name":"A","description":"d","httpMethod":"GET","endpointTemplate":"https://x.example/","isEnabled":true,"risk":"ReadOnly","requiresApproval":false,"timeoutSeconds":30,"annotation":"Looking up ${value}"}""");
        var mcp = Parse<UpdateManagedMcpToolRequest>(
            """{"isEnabled":true,"risk":"ReadOnly","requiresApproval":false,"annotation":"Reading ${path}"}""");

        Assert.Equal("Looking up ${value}", api.ToCommand().Annotation);
        Assert.Equal("Reading ${path}", mcp.ToCommand().Annotation);
    }

    [Fact]
    public void Request_CarriesTheExecutionModeToTheCommands_AndAnOmittedOneStaysNull()
    {
        var api = Parse<SaveApiToolRequest>(
            """{"name":"A","description":"d","httpMethod":"GET","endpointTemplate":"https://x.example/","isEnabled":true,"risk":"ReadOnly","requiresApproval":false,"timeoutSeconds":30,"executionMode":"Background"}""");
        var apiOmitted = Parse<SaveApiToolRequest>(
            """{"name":"A","description":"d","httpMethod":"GET","endpointTemplate":"https://x.example/","isEnabled":true,"risk":"ReadOnly","requiresApproval":false,"timeoutSeconds":30}""");
        var mcp = Parse<UpdateManagedMcpToolRequest>(
            """{"isEnabled":true,"risk":"Write","requiresApproval":true,"executionMode":"Background"}""");
        var mcpOmitted = Parse<UpdateManagedMcpToolRequest>(
            """{"isEnabled":true,"risk":"Write","requiresApproval":true}""");

        Assert.Equal(ToolExecutionMode.Background, api.ToCommand().ExecutionMode);
        Assert.Null(apiOmitted.ToCommand().ExecutionMode);
        Assert.Equal(ToolExecutionMode.Background, mcp.ToCommand().ExecutionMode);
        Assert.Null(mcpOmitted.ToCommand().ExecutionMode);
    }

    [Fact]
    public async Task CreateAndUpdateApiTool_ThroughTheController_StoreReturnAndKeepTheExecutionMode()
    {
        var (controller, _, _) = Create();
        var request = ApiRequest(null) with { ExecutionMode = ToolExecutionMode.Background };

        var created = Assert.IsType<CreatedAtActionResult>(await controller.CreateApiTool(request, Ct));
        var record = Assert.IsType<ApiToolRecord>(created.Value);
        Assert.Equal(ToolExecutionMode.Background, record.ExecutionMode);

        // An update that does not name the mode keeps it.
        var updated = Assert.IsType<OkObjectResult>(await controller.UpdateApiTool(record.Id, ApiRequest(null) with { ExecutionMode = null }, Ct));
        Assert.Equal(ToolExecutionMode.Background, Assert.IsType<ApiToolRecord>(updated.Value).ExecutionMode);

        var listed = Assert.IsType<OkObjectResult>(await controller.ListApiTools(Ct));
        Assert.Equal(ToolExecutionMode.Background, Assert.Single(Assert.IsAssignableFrom<IEnumerable<ApiToolRecord>>(listed.Value)).ExecutionMode);
    }

    [Fact]
    public async Task CreateApiTool_ReturnsTheTrimmedAnnotation_AndListingShowsIt()
    {
        var (controller, _, _) = Create();

        var created = Assert.IsType<CreatedAtActionResult>(await controller.CreateApiTool(ApiRequest("  Looking up ${value}  "), Ct));
        Assert.Equal("Looking up ${value}", Assert.IsType<ApiToolRecord>(created.Value).Annotation);

        var listed = Assert.IsType<OkObjectResult>(await controller.ListApiTools(Ct));
        Assert.Equal("Looking up ${value}", Assert.Single(Assert.IsAssignableFrom<IEnumerable<ApiToolRecord>>(listed.Value)).Annotation);
    }

    [Fact]
    public async Task CreateApiTool_AnnotationWithAnUnknownPlaceholder_Is400()
    {
        var (controller, _, _) = Create();

        var result = await controller.CreateApiTool(ApiRequest("Looking up ${nope}"), Ct);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task UpdateApiTool_AnnotationTooLong_Is400_AndBlankClearsIt()
    {
        var (controller, _, _) = Create();
        var created = Assert.IsType<CreatedAtActionResult>(await controller.CreateApiTool(ApiRequest("Looking up ${value}"), Ct));
        var id = Assert.IsType<ApiToolRecord>(created.Value).Id;

        Assert.IsType<BadRequestObjectResult>(
            await controller.UpdateApiTool(id, ApiRequest(new string('a', ToolAnnotationRules.MaxLength + 1)), Ct));

        var cleared = Assert.IsType<OkObjectResult>(await controller.UpdateApiTool(id, ApiRequest("  "), Ct));
        Assert.Null(Assert.IsType<ApiToolRecord>(cleared.Value).Annotation);
    }

    [Fact]
    public async Task UpdateApiTool_BodyWithoutAnnotation_KeepsTheLabel_AndAnEmptyStringClearsIt()
    {
        var (controller, _, _) = Create();
        var created = Assert.IsType<CreatedAtActionResult>(await controller.CreateApiTool(ApiRequest("Looking up ${value}"), Ct));
        var id = Assert.IsType<ApiToolRecord>(created.Value).Id;
        const string Body = """
            {"name":"Lookup","description":"Looks up an item.","httpMethod":"GET","endpointTemplate":"https://api.example.com/items/{{value}}",
             "contentType":"application/json","parameters":[{"name":"value","description":"Item value","type":"string","required":true}],
             "isEnabled":true,"risk":"ReadOnly","requiresApproval":false,"requiredRoles":[],"requiredPermissions":[],"timeoutSeconds":30
             {0}}
            """;

        var omitted = Parse<SaveApiToolRequest>(Body.Replace("{0}", string.Empty));
        Assert.Null(omitted.Annotation);
        var kept = Assert.IsType<OkObjectResult>(await controller.UpdateApiTool(id, omitted, Ct));
        Assert.Equal("Looking up ${value}", Assert.IsType<ApiToolRecord>(kept.Value).Annotation);

        var empty = Parse<SaveApiToolRequest>(Body.Replace("{0}", ",\"annotation\":\"\""));
        Assert.Equal(string.Empty, empty.Annotation);
        var cleared = Assert.IsType<OkObjectResult>(await controller.UpdateApiTool(id, empty, Ct));
        Assert.Null(Assert.IsType<ApiToolRecord>(cleared.Value).Annotation);
    }

    [Fact]
    public async Task UpdateMcpTool_BodyWithoutAnnotation_KeepsTheLabel_AndAnEmptyStringClearsIt()
    {
        var (controller, catalog, management) = Create();
        var server = await management.CreateMcpServerAsync(
            Tenant, new SaveMcpServerCommand("Files", "mcp-server", null, null, true), Ct);
        var tool = new ManagedMcpTool(
            "read", "mcp_files_read_1", "Reads.", "{}", [], true, ToolRisk.ReadOnly, false, [], []) { Annotation = "Reading ${path}" };
        await catalog.UpsertMcpServerAsync(server with { Tools = [tool], Status = "Ready" }, Ct);

        var omitted = Parse<UpdateManagedMcpToolRequest>(
            """{"isEnabled":true,"risk":"ReadOnly","requiresApproval":false,"requiredRoles":[],"requiredPermissions":[]}""");
        var kept = Assert.IsType<OkObjectResult>(await controller.UpdateMcpTool(server.Id, tool.ExposedName, omitted, Ct));
        Assert.Equal("Reading ${path}", Assert.Single(Assert.IsType<McpServerRecord>(kept.Value).Tools).Annotation);

        var empty = Parse<UpdateManagedMcpToolRequest>(
            """{"isEnabled":true,"risk":"ReadOnly","requiresApproval":false,"requiredRoles":[],"requiredPermissions":[],"annotation":""}""");
        var cleared = Assert.IsType<OkObjectResult>(await controller.UpdateMcpTool(server.Id, tool.ExposedName, empty, Ct));
        Assert.Null(Assert.Single(Assert.IsType<McpServerRecord>(cleared.Value).Tools).Annotation);
    }

    [Fact]
    public async Task UpdateMcpTool_SetsTheAnnotation_AndTooLongIs400()
    {
        var (controller, catalog, management) = Create();
        var server = await management.CreateMcpServerAsync(
            Tenant, new SaveMcpServerCommand("Files", "mcp-server", null, null, true), Ct);
        var tool = new ManagedMcpTool(
            "read", "mcp_files_read_1", "Reads.", "{}", [], true, ToolRisk.ReadOnly, false, [], []);
        await catalog.UpsertMcpServerAsync(server with { Tools = [tool], Status = "Ready" }, Ct);

        var ok = Assert.IsType<OkObjectResult>(await controller.UpdateMcpTool(
            server.Id, tool.ExposedName, new UpdateManagedMcpToolRequest(true, ToolRisk.ReadOnly, false, [], [], "  Reading ${path} "), Ct));
        Assert.Equal("Reading ${path}", Assert.Single(Assert.IsType<McpServerRecord>(ok.Value).Tools).Annotation);

        var tooLong = await controller.UpdateMcpTool(
            server.Id,
            tool.ExposedName,
            new UpdateManagedMcpToolRequest(true, ToolRisk.ReadOnly, false, [], [], new string('a', ToolAnnotationRules.MaxLength + 1)),
            Ct);
        Assert.IsType<BadRequestObjectResult>(tooLong);
    }
}
