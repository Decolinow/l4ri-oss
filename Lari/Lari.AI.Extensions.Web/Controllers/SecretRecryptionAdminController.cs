using System.Security.Claims;
using Lari.AI.Api.Security;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Extensions.Web;
using Lari.AI.Runtime.Identity.Application;
using Lari.AI.Runtime.Secrets.Recryption;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// Host-level re-encryption of the stored secrets at <c>api/admin/encryption/recryption</c>, the last step of a rotation of
/// <c>LARI_ENCRYPTION_KEY</c>: it rewrites in the background every value that still depends on a retired key and reports when the key
/// can be removed from <c>LARI_ENCRYPTION_PREVIOUS_KEYS</c>. It covers every tenant, so it needs the host-level
/// <c>lari.tenants.manage</c> permission (the <c>TenantCatalogManage</c> policy) and a tenant claim (the audit entry is filed under it). Starting a run is written to the security audit store.
/// </summary>
[ApiController]
[Authorize(Policy = LariAuthorizationPolicyNames.TenantCatalogManage)]
[RequireTenantClaim]
[Route("api/admin/encryption/recryption")]
public sealed class SecretRecryptionAdminController : ControllerBase
{
    private readonly SecretRecryptionService _recryption;
    private readonly ISecurityAuditStore? _audit;
    private readonly ILogger<SecretRecryptionAdminController>? _logger;

    /// <summary>Creates the controller.</summary>
    /// <param name="recryption">The service that re-encrypts the stored secrets.</param>
    /// <param name="audit">Security audit trail; when absent a run is not audited.</param>
    /// <param name="logger">Logs a failed audit write.</param>
    public SecretRecryptionAdminController(
        SecretRecryptionService recryption,
        ISecurityAuditStore? audit = null,
        ILogger<SecretRecryptionAdminController>? logger = null)
    {
        _recryption = recryption;
        _audit = audit;
        _logger = logger;
    }

    /// <summary>The body of <c>POST</c>: a dry run counts the values that depend on a retired key and writes nothing.</summary>
    public sealed record StartRequest(bool DryRun = false);

    /// <summary>
    /// <c>GET api/admin/encryption/recryption</c>. The key id values are written with, and the progress of the run that is going on or the
    /// result of the last one (<c>latest</c>, <see langword="null"/> when none ran since the host started). <c>canRemovePreviousKeys</c>
    /// says whether no stored value depends on a retired key any more.
    /// </summary>
    [HttpGet]
    public IActionResult GetStatus()
        => Ok(new { supported = _recryption.IsSupported, currentKeyId = _recryption.CurrentKeyId, latest = Describe(_recryption.GetLatest()) });

    /// <summary>
    /// <c>POST api/admin/encryption/recryption</c>. Starts a run in the background and answers <c>202</c> with its report; poll
    /// <c>GET</c> for the progress. <c>409</c> with the running report when a run is already going on; <c>409</c> when the host's
    /// encryption service cannot tell values apart by key. Safe to repeat: a run only rewrites values that are not under the current key.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Start([FromBody] StartRequest? request, CancellationToken cancellationToken)
    {
        var dryRun = request?.DryRun ?? false;
        if (!_recryption.IsSupported)
        {
            return Conflict(new { message = "The host's secret encryption service does not name its keys, so stored values cannot be re-encrypted by key." });
        }

        var report = _recryption.Start(dryRun, out var started);
        if (!started)
        {
            return Conflict(new { message = "A re-encryption run is already going on.", latest = Describe(report) });
        }

        if (_audit is not null)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            var tenantId = User.FindFirstValue(LariClaimTypes.TenantId) ?? string.Empty;
            await SecurityAuditWriter.RecordAfterCommitAsync(
                _audit,
                new SecurityAuditEntry(
                    Guid.CreateVersion7(), tenantId, userId, report.RunId.ToString(), SecurityAuditAction.SecretRecryptionStarted,
                    $"{{\"dryRun\":{(dryRun ? "true" : "false")}}}", DateTimeOffset.UtcNow),
                _logger);
        }

        return report.State == RecryptionRunState.Failed ? Conflict(new { message = report.Error, latest = Describe(report) }) : Accepted(Describe(report));
    }

    private static object? Describe(RecryptionRunReport? report)
        => report is null
            ? null
            : new
            {
                runId = report.RunId,
                state = report.State.ToString(),
                dryRun = report.DryRun,
                currentKeyId = report.CurrentKeyId,
                startedAt = report.StartedAt,
                finishedAt = report.FinishedAt,
                remainingUnderOldKeys = report.RemainingUnderOldKeys,
                canRemovePreviousKeys = report.CanRemovePreviousKeys,
                error = report.Error,
                sources = report.Sources.Select(source => new
                {
                    source = source.Source,
                    scanned = source.Scanned,
                    alreadyCurrent = source.AlreadyCurrent,
                    rewritten = source.Rewritten,
                    wouldRewrite = source.WouldRewrite,
                    unreadable = source.Unreadable,
                    skipped = source.Skipped,
                    incomplete = source.Incomplete,
                    error = source.Error
                })
            };
}
