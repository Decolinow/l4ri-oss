using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Security.Claims;

namespace Lari.AI.Api.Controllers;

/// <summary>Budget status for the caller, read by the chat to warn before a run is refused. Any authenticated caller; no extra permission.</summary>
[ApiController]
[Authorize]
[Route("api/lari/budgets")]
public sealed class BudgetsController : ControllerBase
{
    private readonly IBudgetService _budgets;

    /// <summary>Builds the controller.</summary>
    /// <param name="budgets">Budget service that computes the status.</param>
    public BudgetsController(IBudgetService budgets)
    {
        _budgets = budgets;
    }

    /// <summary>
    /// The most restrictive active budget that applies to the caller: the tenant budgets and the caller's own user budgets,
    /// plus the budgets scoped to <paramref name="agentId"/> when one is given. Without an agent id, agent-scoped budgets are
    /// not part of the answer (they apply to runs of that agent only).
    /// </summary>
    [HttpGet("status")]
    public async Task<IActionResult> Status([FromQuery] string? agentId, CancellationToken cancellationToken)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId);
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized();
        }

        string? normalizedAgentId = null;
        if (!string.IsNullOrWhiteSpace(agentId))
        {
            // Budgets store the agent id in its canonical lower-case "D" form and match it ordinally.
            if (!Guid.TryParse(agentId, out var parsed))
            {
                return BadRequest(new { message = "agentId must be an agent id (a GUID)." });
            }

            normalizedAgentId = parsed.ToString();
        }

        return Ok(await _budgets.GetStatusAsync(
            tenantId,
            userId,
            normalizedAgentId,
            cancellationToken));
    }
}
