using Lari.AI.Runtime.Security;
using System.Security.Claims;
using Lari.AI.Api.Controllers;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Integrations.Application;
using Lari.AI.Runtime.Integrations.Infrastructure.InMemory;
using Lari.AI.Runtime.Integrations.ManagedApi;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Controllers;

/// <summary><c>POST api/admin/integrations/api-tools/{id}/test</c>: a failing tool answers 400, a caller that went away is not a failure.</summary>
public sealed class IntegrationsAdminTestApiToolTests
{
    private const string Tenant = "tenant-a";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw exception;
    }

    private static async Task<(IntegrationsAdminController Controller, Guid ToolId)> CreateAsync(Exception failure)
    {
        var catalog = new InMemoryIntegrationCatalogStore();
        var management = new DefaultIntegrationManagementService(catalog);
        var request = new SaveApiToolRequest(
            "Lookup", "Looks up an item.", "GET", "https://api.example.com/items", null, "application/json", null,
            [], true, ToolRisk.ReadOnly, false, [], [], 30);
        var tool = await management.CreateApiToolAsync(Tenant, request.ToCommand(), Ct);
        var controller = new IntegrationsAdminController(catalog, management, new ManagedToolInvoker(catalog, OutboundHttpClients.FromUnguarded(new HttpClient(new ThrowingHandler(failure)))))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(LariClaimTypes.TenantId, Tenant)], "test"))
                }
            }
        };
        return (controller, tool.Id);
    }

    [Fact]
    public async Task TestApiTool_AToolThatFails_AnswersBadRequestWithTheMessage()
    {
        var (controller, id) = await CreateAsync(new HttpRequestException("upstream refused"));

        var result = await controller.TestApiTool(id, new TestManagedToolRequest("{}"), Ct);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task TestApiTool_TheCallerCancels_PropagatesTheCancellationInsteadOfAnswering400()
    {
        using var cts = new CancellationTokenSource();
        var (controller, id) = await CreateAsync(new OperationCanceledException());
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => controller.TestApiTool(id, new TestManagedToolRequest("{}"), cts.Token));
    }
}
