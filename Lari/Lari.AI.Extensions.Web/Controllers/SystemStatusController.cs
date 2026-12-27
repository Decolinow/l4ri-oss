using Lari.AI.Api.Security;
using System.Security.Claims;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Tools.Ports;
using Lari.AI.Extensions.Web.Status;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The state of the install in one call, for the System status screen: model providers, stores, budgets and a "needs
/// attention" list for any administrator, plus a <c>host</c> section (persistence backend, storage provider, telemetry hosts,
/// remote MCP hosts, build, health probes) only for a caller that holds the platform permission <c>lari.platform.view</c>
/// (and nothing else: <c>lari.tenants.manage</c> does not open it). The Storage and health view reads <c>storage</c>: the tenant's own
/// figures for every administrator, the install-wide ones (database sizes, Redis memory, disk, object storage) under the same permission,
/// cached for ten minutes. No secret and no path leaves.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.StatusView)]
[RequireTenantClaim]
[Route("api/admin/system")]
public sealed class SystemStatusController(
    SystemStatusService status, StorageStatusService storage, IEnumerable<IApprovalAccessCheck>? accessChecks = null) : ControllerBase
{
    /// <summary>
    /// <c>GET api/admin/system/status</c>. Requires the <c>lari.status.view</c> permission policy and a tenant claim. Answers <c>200</c> with the
    /// <see cref="SystemStatusReport"/> of the caller's tenant (providers, vector and graph stores, budgets, approvals, the attention list and
    /// the sections that could not be collected); the <c>host</c> section is included only when the caller holds <c>lari.platform.view</c>,
    /// otherwise <c>hostWithheld</c> is true. The answer comes from per-tenant and host caches, not from a fresh collection.
    /// </summary>
    /// <param name="cancellationToken">Aborts the request.</param>
    /// <returns><c>200</c> with the report; <c>401</c> when the principal has no tenant claim, <c>403</c> without the status permission.</returns>
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken cancellationToken)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        // Host-level figures need the platform permission (given to the bootstrap administrator): a tenant administrator sees only the tenant.
        var includeHost = User.HasClaim(LariClaimTypes.Permission, LariPermissions.PlatformView);
        return Ok(await ReportAsync(tenantId, includeHost, cancellationToken));
    }

    /// <summary>
    /// The same view as <c>status</c>, as Markdown for a support request: the build, the card values, the health rows, the thresholds
    /// and the attention list of the caller (the host part only with the platform permission). Carries no secret.
    /// </summary>
    [HttpGet("status/support-report")]
    public async Task<IActionResult> GetSupportReport(CancellationToken cancellationToken)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        var includeHost = User.HasClaim(LariClaimTypes.Permission, LariPermissions.PlatformView);
        var report = await ReportAsync(tenantId, includeHost, cancellationToken);
        return Content(SupportReportBuilder.Build(report), "text/markdown; charset=utf-8");
    }
    // The approval counts are totals of the tenant and cannot be narrowed: who does not reach everything is given none. The cached
    // report is shared, so they are left out of a copy.
    private async Task<SystemStatusReport> ReportAsync(string tenantId, bool includeHost, CancellationToken cancellationToken)
    {
        var report = await status.GetAsync(tenantId, includeHost, cancellationToken);
        return await ApprovalAccess.MayReadUnknownWorkAsync(accessChecks, tenantId, User.FindFirstValue(ClaimTypes.NameIdentifier),
            owner: null, brandId: null, PermissionCeilings.FromPrincipal(User), cancellationToken)
            ? report
            : report with { Approvals = null };
    }

    /// <summary>
    /// The storage figures of the install, from the cache (ten minutes): <c>tenant</c> for every administrator, <c>host</c> only for a
    /// caller that holds <c>lari.platform.view</c> (<c>hostWithheld</c> says it was left out).
    /// </summary>
    [HttpGet("storage")]
    public async Task<IActionResult> GetStorage(CancellationToken cancellationToken)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        var includeHost = User.HasClaim(LariClaimTypes.Permission, LariPermissions.PlatformView);
        return Ok(await storage.GetAsync(tenantId, includeHost, cancellationToken));
    }

    /// <summary>
    /// Recomputes the storage figures now and returns them. Accepted once a minute per part and per tenant: another call inside the minute
    /// answers 429 with <c>Retry-After</c> (seconds). It makes the host work, so it also needs <c>lari.system.configure</c>.
    /// </summary>
    [Authorize(Policy = LariPermissions.SystemConfigure)]
    [HttpPost("storage/refresh")]
    public async Task<IActionResult> RefreshStorage(CancellationToken cancellationToken)
    {
        var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
        var includeHost = User.HasClaim(LariClaimTypes.Permission, LariPermissions.PlatformView);
        var result = await storage.RefreshAsync(tenantId, includeHost, cancellationToken);
        if (result.Report is { } report)
        {
            return Ok(report);
        }

        var seconds = (int)Math.Ceiling(result.RetryAfter!.Value.TotalSeconds);
        Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return StatusCode(StatusCodes.Status429TooManyRequests, new { message = $"The storage figures were refreshed a moment ago. Try again in {seconds} seconds." });
    }
}
