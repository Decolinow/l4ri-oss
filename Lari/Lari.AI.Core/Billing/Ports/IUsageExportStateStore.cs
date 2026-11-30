using Lari.AI.Core.Billing.Domain;

namespace Lari.AI.Core.Billing.Ports;

/// <summary>
/// Durable state of the Parquet usage export: which tenant, UTC day and dataset was exported, with how many rows and in which manifest
/// version, and the per-tenant status of the last run. It lives in Core because the raw-row retention reads it (a day is deleted only
/// when its export exists with an equal row count), while the export job itself lives in <c>Lari.AI.Analytics.Parquet</c>.
/// Only the MongoDB and PostgreSQL stores are durable; a host with neither registers no store, the export service is then not
/// registered either, and the retention refuses to run.
/// </summary>
public interface IUsageExportStateStore
{
    /// <summary>The day states of the tenant inside <paramref name="from"/> and <paramref name="toInclusive"/>, oldest day first (all datasets).</summary>
    ValueTask<IReadOnlyList<UsageExportDayState>> ListDaysAsync(
        string tenantId, DateOnly from, DateOnly toInclusive, CancellationToken cancellationToken = default);

    /// <summary>Writes the day state, replacing the one of the same tenant, day and dataset.</summary>
    ValueTask SaveDayAsync(UsageExportDayState state, CancellationToken cancellationToken = default);

    /// <summary>Deletes the day states of the listed days (every dataset), so the next run exports them again (repricing, force).</summary>
    ValueTask InvalidateDaysAsync(string tenantId, IReadOnlyCollection<DateOnly> days, CancellationToken cancellationToken = default);

    /// <summary>The status of the tenant (an empty status when it was never exported).</summary>
    ValueTask<UsageExportStatus> GetStatusAsync(string tenantId, CancellationToken cancellationToken = default);

    /// <summary>Saves the export status.</summary>
    ValueTask SaveStatusAsync(UsageExportStatus status, CancellationToken cancellationToken = default);
}
