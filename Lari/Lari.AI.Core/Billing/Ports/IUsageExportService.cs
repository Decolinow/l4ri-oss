using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// The Parquet export of the usage ledger, the generation rows and the daily rollups of one tenant, implemented in
/// <c>Lari.AI.Analytics.Parquet</c> and used by the administration endpoints and the scheduled job.
/// </summary>
public interface IUsageExportService
{
    /// <summary>
    /// Exports the closed days of the request that need it (no state, a changed row count, a rolled day that changed, another schema
    /// version, an invalidated day, or <see cref="UsageExportRequest.Force"/>). Throws <see cref="UsageExportInProgressException"/>
    /// when another run of the tenant holds the lease. A failure is returned in <see cref="UsageExportResult.Errors"/> and in the
    /// status; the next run resumes.
    /// </summary>
    ValueTask<UsageExportResult> RunAsync(string tenantId, UsageExportRequest request, CancellationToken cancellationToken = default);

    /// <summary>Returns the export status of the tenant.</summary>
    ValueTask<UsageExportStatus> GetStatusAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>The status with the host switch, the tenant's module enablement, the datasets and the next scheduled run.</summary>
    ValueTask<UsageExportOverview> GetOverviewAsync(string tenantId, CancellationToken cancellationToken = default);
}
