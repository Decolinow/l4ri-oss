using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Extensions.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>What agents reported with <c>report_problem</c> at <c>api/admin/agent-problems</c>, for those who manage agents.</summary>
[ApiController]
[Authorize(Policy = LariPermissions.AgentsManage)]
[RequireTenantClaim]
[Route("api/admin/agent-problems")]
public sealed class ProblemReportsAdminController(IProblemReportStore? store = null) : ControllerBase
{
    private const int MaxReports = 500;

    /// <summary>The tenant's groups of reports, last reported first, at most <paramref name="limit"/> (1 to 500, default 100).</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        if (store is null) return Ok(Array.Empty<object>());

        var reports = await store.ListAsync(User.FindFirstValue(LariClaimTypes.TenantId)!, Math.Clamp(limit, 1, MaxReports), cancellationToken);
        return Ok(reports.Select(report => new
        {
            agentId = report.AgentId.Value,
            report.Category,
            report.ToolName,
            report.Summary,
            report.Count,
            report.FirstSeenAt,
            report.LastSeenAt,
            lastRunId = report.LastRunId.Value
        }));
    }
}
