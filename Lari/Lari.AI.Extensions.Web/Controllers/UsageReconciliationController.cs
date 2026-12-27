using Lari.AI.Api.Security;
using System.Security.Claims;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.ChannelSettings;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Runtime.Billing.Application;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>Explains the difference between the usage report and the run list of the administrator's own tenant.</summary>
[ApiController]
[Authorize(Policy = LariPermissions.UsageRead)]
[RequireTenantClaim]
[Route("api/admin/analytics/usage/reconciliation")]
public sealed class UsageReconciliationController : ControllerBase
{
    private readonly UsageReconciliationService _reconciliation;

    /// <summary>Builds the controller over the usage stores the host has.</summary>
    public UsageReconciliationController(
        IEmbeddingUsageStore? ledger = null,
        IGenerationUsageStore? generation = null,
        IUsageRollupStore? rollups = null,
        UsageAnalyticsOptions? options = null,
        IWhatsAppSpendStore? whatsApp = null)
        => _reconciliation = new UsageReconciliationService(ledger, generation, rollups, options, whatsApp);

    /// <summary>
    /// The spend of the window split by run, by rows of no run, by media generation and by WhatsApp messages, per currency. The window and its limits are those of
    /// <c>GET api/admin/analytics/usage</c>: the last 30 days by default, and <c>400</c> when it is inverted or too long.
    /// </summary>
    /// <param name="from">Start of the window; 30 days before <paramref name="to"/> when omitted.</param>
    /// <param name="to">End of the window (inclusive); now when omitted.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <param name="restrictions">Host rules about who sees only their own part of the company.</param>
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, CancellationToken cancellationToken,
        [FromServices] IEnumerable<ICompanyViewRestriction>? restrictions = null)
    {
        if (await CompanyViewRestriction.AppliesAsync(restrictions, TenantId, User.FindFirstValue(ClaimTypes.NameIdentifier), cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "company_view_restricted", message = "These figures are of the whole company and you see only your own part of it." });
        }

        var until = to ?? DateTimeOffset.UtcNow;
        var since = from ?? (until - DateTimeOffset.MinValue > TimeSpan.FromDays(30) ? until.AddDays(-30) : DateTimeOffset.MinValue);
        if (since > until)
        {
            return BadRequest(new { message = "'from' must be earlier than 'to'." });
        }

        if (until - since > TimeSpan.FromDays(AdminController.MaxUsageReportDays))
        {
            return BadRequest(new { message = $"The window must be at most {AdminController.MaxUsageReportDays} days." });
        }

        return Ok(await _reconciliation.GetReportAsync(TenantId, since, until, cancellationToken));
    }

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
}
