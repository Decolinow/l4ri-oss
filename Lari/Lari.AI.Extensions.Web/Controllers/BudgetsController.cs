using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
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
    private readonly IAuthorizationService? _authorization;
    private readonly IEnumerable<ICompanyViewRestriction>? _restrictions;

    /// <summary>Builds the controller.</summary>
    /// <param name="budgets">Budget service that computes the status.</param>
    /// <param name="authorization">Decides who may read the amounts of a shared budget; without it nobody does.</param>
    /// <param name="restrictions">Host rules about who sees only their own part of the company.</param>
    public BudgetsController(IBudgetService budgets, IAuthorizationService? authorization = null,
        IEnumerable<ICompanyViewRestriction>? restrictions = null)
    {
        _budgets = budgets;
        _authorization = authorization;
        _restrictions = restrictions;
    }

    /// <summary>
    /// The most restrictive active budget that applies to the caller: the tenant budgets and the caller's own user budgets,
    /// plus the budgets scoped to <paramref name="agentId"/> when one is given. Without an agent id, agent-scoped budgets are
    /// not part of the answer (they apply to runs of that agent only). A budget that is not the caller's own counts what other
    /// people spent: without <c>lari.usage.read</c> its amounts (limit, usage, remaining) are <c>null</c> and only the share used,
    /// <c>isAlert</c> and <c>isExceeded</c> are answered. A caller restricted to a part of the company gets no share either,
    /// only those two states, whatever their permissions.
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

        var status = await _budgets.GetStatusAsync(tenantId, userId, normalizedAgentId, cancellationToken);
        if (string.Equals(status.Budget.UserId, userId, StringComparison.Ordinal))
        {
            return Ok(status);
        }

        var restricted = await CompanyViewRestriction.AppliesAsync(_restrictions, tenantId, userId, cancellationToken);
        if (!restricted && await MayReadSpendAsync())
        {
            return Ok(status);
        }

        return Ok(new
        {
            budget = new
            {
                userId = (string?)null,
                agentId = status.Budget.AgentId,
                limitType = status.Budget.LimitType.ToString(),
                period = status.Budget.Period.ToString(),
                isActive = status.Budget.IsActive,
                isUnlimited = status.Budget.IsUnlimited,
                limit = (decimal?)null,
                currency = (string?)null
            },
            currentUsage = (decimal?)null,
            remaining = (decimal?)null,
            // Whole percents, rounded down: a finer figure would let the spend of others be followed call by call.
            usagePercentage = restricted ? (decimal?)null : Math.Floor(status.UsagePercentage * 100) / 100,
            status.IsAlert,
            status.IsExceeded
        });
    }

    private async Task<bool> MayReadSpendAsync()
        => _authorization is not null && (await _authorization.AuthorizeAsync(User, LariPermissions.UsageRead)).Succeeded;
}
