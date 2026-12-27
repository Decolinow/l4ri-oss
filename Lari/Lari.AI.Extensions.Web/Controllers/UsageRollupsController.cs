using Lari.AI.Api.Security;
using System.Security.Claims;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The daily usage rollups of the administrator's own tenant: their state, and the manual recompute that marks days to be rebuilt from
/// the raw rows. The usage report itself is <c>GET api/admin/analytics/usage</c>.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.BillingManage)]
[RequireTenantClaim]
[Route("api/admin/analytics/usage/rollups")]
public sealed class UsageRollupsController : ControllerBase
{
    private readonly IUsageRollupAdminService _rollups;
    private readonly IUsageRepricingService _repricing;

    /// <summary>Builds the controller.</summary>
    /// <param name="rollups">Admin service for the rollup status and the recompute.</param>
    /// <param name="repricing">Service that re-prices ledger rows of an interval.</param>
    public UsageRollupsController(IUsageRollupAdminService rollups, IUsageRepricingService repricing)
    {
        _rollups = rollups;
        _repricing = repricing;
    }

    /// <summary>The body of <c>POST reprice</c>: the first and the last UTC day (both inclusive); a dry run counts and writes nothing.</summary>
    public sealed record RepriceRequest(DateOnly Since, DateOnly Until, bool DryRun = false);

    /// <summary>The body of <c>POST recompute</c>: the first and the last UTC day to rebuild (both inclusive).</summary>
    public sealed record RecomputeRequest(DateOnly Since, DateOnly Until);

    /// <summary>The state of the rollups: enabled, last pass and verification, rolled and dirty days, the purge watermark and the ledger outbox.</summary>
    [HttpGet]
    public async Task<IActionResult> GetStatus(CancellationToken cancellationToken)
        => Ok(await _rollups.GetStatusAsync(TenantId, cancellationToken));

    /// <summary>
    /// Marks the rolled days of the interval dirty so the job rebuilds them from the raw rows. 400 above 400 days; 409 when the interval
    /// starts before the days whose raw rows the retention deleted.
    /// </summary>
    [HttpPost("recompute")]
    public async Task<IActionResult> Recompute([FromBody] RecomputeRequest request, CancellationToken cancellationToken)
    {
        var result = await _rollups.RecomputeAsync(
            TenantId, User.FindFirstValue(ClaimTypes.NameIdentifier), request.Since, request.Until, cancellationToken);
        return result.Outcome switch
        {
            UsageRecomputeOutcome.Marked => Ok(new { markedDays = result.MarkedDays }),
            UsageRecomputeOutcome.BeforeRawPurge => Conflict(new { message = result.Message }),
            _ => BadRequest(new { message = result.Message })
        };
    }

    /// <summary>
    /// Prices the token rows of the ledger in the interval again with today's prices and rewrites the cost fields of the rows that changed
    /// (generation rows stay as charged; a row with no price now keeps its cost). The changed days are marked dirty for the rollups (and the
    /// Parquet export state is cleared for them too, so the export writes them again), and the action is audited. 400 above 92 days; 409 when the interval starts before <c>rawPurgedBefore</c>.
    /// </summary>
    [HttpPost("~/api/admin/analytics/usage/reprice")]
    public async Task<IActionResult> Reprice([FromBody] RepriceRequest request, CancellationToken cancellationToken)
    {
        var result = await _repricing.RepriceAsync(
            TenantId, User.FindFirstValue(ClaimTypes.NameIdentifier), request.Since, request.Until, request.DryRun, cancellationToken);
        return result.Outcome switch
        {
            UsageRepriceOutcome.Done => Ok(new
            {
                rows = result.Rows,
                changed = result.Changed,
                skipped = result.Skipped,
                unavailable = result.Unavailable,
                daysMarked = result.DaysMarked,
                dryRun = result.DryRun,
                generationPriced = result.GenerationPriced,
                byModel = (result.ByModel ?? []).Select(item => new
                {
                    provider = item.Provider,
                    model = item.Model,
                    currency = item.Currency,
                    rows = item.Rows,
                    costBefore = item.CostBefore,
                    costAfter = item.CostAfter
                })
            }),
            UsageRepriceOutcome.BeforeRawPurge => Conflict(new { message = result.Message }),
            _ => BadRequest(new { message = result.Message })
        };
    }

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
}
