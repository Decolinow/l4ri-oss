using Lari.AI.Api.Security;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Identity.Auditing;
using Lari.AI.Core.Identity.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lari.AI.Api.Controllers;

/// <summary>
/// The Parquet export of the usage data for the administrator's own tenant: its status, and a manual run for an interval. The export
/// itself (<c>Lari.AI.Analytics.Parquet</c>) is optional; when the host did not register it every route answers 404 <c>export_not_configured</c>.
/// </summary>
[ApiController]
[Authorize(Policy = LariPermissions.BillingManage)]
[RequireTenantClaim]
[Route("api/admin/analytics/usage/export")]
public sealed class UsageExportAdminController : ControllerBase
{
    /// <summary>The longest interval one manual run may cover, in days.</summary>
    public const int MaxDays = 400;

    private readonly IUsageExportService? _export;
    private readonly Lari.AI.Core.Identity.Ports.ISecurityAuditStore? _audit;
    private readonly TimeProvider _time;

    /// <summary>Builds the controller.</summary>
    /// <param name="export">The Parquet export service; <c>null</c> when the host did not register it (every route then answers 404 <c>export_not_configured</c>).</param>
    /// <param name="audit">Optional security audit store.</param>
    /// <param name="time">Clock used for the default interval; defaults to <see cref="TimeProvider.System"/>.</param>
    public UsageExportAdminController(
        IUsageExportService? export = null,
        Lari.AI.Core.Identity.Ports.ISecurityAuditStore? audit = null,
        TimeProvider? time = null)
    {
        _export = export;
        _audit = audit;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The body of <c>POST</c>: the datasets by name (default: the configured ones), the first and last UTC day (both inclusive, default: everything closed) and a force flag.</summary>
    public sealed record ExportRequestBody(string[]? Datasets = null, DateOnly? Since = null, DateOnly? Until = null, bool Force = false);

    /// <summary>The export status of the tenant: last run, last success, last error, totals, the host switch, the module, the datasets and the next scheduled run.</summary>
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken cancellationToken)
    {
        if (_export is null)
        {
            return NotConfigured();
        }

        var overview = await _export.GetOverviewAsync(TenantId, cancellationToken);
        return Ok(new
        {
            lastRunAt = overview.Status.LastRunAt,
            lastSuccessAt = overview.Status.LastSuccessAt,
            lastError = overview.Status.LastError,
            filesWritten = overview.Status.FilesWritten,
            rowsWritten = overview.Status.RowsWritten,
            enabled = overview.Enabled,
            moduleEnabled = overview.ModuleEnabled,
            datasets = overview.Datasets.Select(DatasetName).ToArray(),
            nextRunAt = overview.NextRunAt
        });
    }

    /// <summary>
    /// Exports the closed days of the interval that need it. 200 with the counts (a failure inside the run is listed in <c>errors</c> and the next
    /// run resumes); 400 for an unknown dataset or an interval that is inverted or longer than 400 days; 403 when the tenant has not enabled the
    /// module; 404 when the export is not configured on this host; 409 while a run of the tenant is in progress.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Run([FromBody] ExportRequestBody? body, CancellationToken cancellationToken)
    {
        if (_export is null)
        {
            return NotConfigured();
        }

        body ??= new ExportRequestBody();
        var datasets = new List<UsageExportDataset>();
        foreach (var name in body.Datasets ?? [])
        {
            var parsed = name.Trim().ToLowerInvariant() switch
            {
                "ledger" => (UsageExportDataset?)UsageExportDataset.Ledger,
                "generation" => UsageExportDataset.Generation,
                "rollup" => UsageExportDataset.Rollup,
                _ => null
            };
            if (parsed is null)
            {
                return BadRequest(new { message = $"Unknown dataset '{name}'; use ledger, generation or rollup." });
            }

            if (!datasets.Contains(parsed.Value)) datasets.Add(parsed.Value);
        }

        if (body.Datasets is { Length: 0 })
        {
            return BadRequest(new { message = "The datasets list is empty; omit it to export the configured datasets." });
        }

        if (body.Since is { } since && body.Until is { } until
            && (until < since || until.DayNumber - since.DayNumber + 1 > MaxDays))
        {
            return BadRequest(new { message = $"The interval must be from 1 to {MaxDays} days, and 'since' must not be after 'until'." });
        }

        var overview = await _export.GetOverviewAsync(TenantId, cancellationToken);
        if (!overview.Enabled)
        {
            return NotConfigured();
        }

        if (!overview.ModuleEnabled)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "module_not_enabled", message = "The tenant has not enabled the usage export module." });
        }

        UsageExportResult result;
        try
        {
            result = await _export.RunAsync(TenantId, new UsageExportRequest(datasets.Count == 0 ? null : datasets, body.Since, body.Until, body.Force), cancellationToken);
        }
        catch (UsageExportInProgressException)
        {
            return Conflict(new { error = "export_in_progress", message = "An export of this tenant is already running." });
        }

        await AuditAsync(datasets, body, result, cancellationToken);
        return Ok(new { daysExported = result.DaysExported, filesWritten = result.FilesWritten, rowsWritten = result.RowsWritten, errors = result.Errors });
    }

    private async Task AuditAsync(List<UsageExportDataset> datasets, ExportRequestBody body, UsageExportResult result, CancellationToken cancellationToken)
    {
        if (_audit is null)
        {
            return;
        }

        var detail = JsonSerializer.Serialize(new
        {
            datasets = datasets.Select(DatasetName).ToArray(),
            since = body.Since?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            until = body.Until?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            force = body.Force,
            days = result.DaysExported,
            files = result.FilesWritten,
            rows = result.RowsWritten,
            errors = result.Errors.Count
        });
        await _audit.RecordAsync(
            new SecurityAuditEntry(Guid.NewGuid(), TenantId, User.FindFirstValue(ClaimTypes.NameIdentifier), "usage-export", SecurityAuditAction.UsageExportRun, detail, _time.GetUtcNow()),
            cancellationToken);
    }

    private static string DatasetName(UsageExportDataset dataset) => dataset switch
    {
        UsageExportDataset.Ledger => "ledger",
        UsageExportDataset.Generation => "generation",
        _ => "rollup"
    };

    private IActionResult NotConfigured()
        => NotFound(new { error = "export_not_configured", message = "The usage export is not configured on this host." });

    private string TenantId => User.FindFirstValue(LariClaimTypes.TenantId) ?? "default";
}
