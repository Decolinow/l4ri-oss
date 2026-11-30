namespace Lari.AI.Core.Billing.Domain;

/// <summary>The three datasets of the Parquet usage export. Ordinals are stored; never reorder.</summary>
public enum UsageExportDataset
{
    /// <summary>The raw rows of the usage ledger.</summary>
    Ledger = 0,

    /// <summary>The generation usage rows.</summary>
    Generation = 1,

    /// <summary>The daily rollup rows.</summary>
    Rollup = 2
}

/// <summary>The shape version of the exported files. A stored day with another version is exported again.</summary>
public static class UsageExportSchema
{
    /// <summary>The current version.</summary>
    public const int Current = 1;
}

/// <summary>
/// What the export wrote for one tenant, UTC day and dataset. A day with no state is exported on the next run.
/// </summary>
/// <param name="Rows">The rows written: the count the export read, so a row that arrived while it ran makes the next run export the day again.</param>
/// <param name="Parts">The files written.</param>
/// <param name="ManifestVersion">The version of the day's manifest that listed these files.</param>
/// <param name="SourceRolledAt">For the rollup dataset: the <c>RolledAt</c> of the rolled day that was exported; null for the raw datasets.</param>
/// <param name="SchemaVersion">The <see cref="UsageExportSchema"/> version of the files.</param>
public sealed record UsageExportDayState(
    string TenantId,
    DateOnly Day,
    UsageExportDataset Dataset,
    long Rows,
    int Parts,
    int ManifestVersion,
    DateTimeOffset ExportedAt,
    DateTimeOffset? SourceRolledAt,
    int SchemaVersion);

/// <summary>The export's bookkeeping for one tenant (an empty status with null instants when the tenant was never exported).</summary>
public sealed record UsageExportStatus(
    string TenantId,
    DateTimeOffset? LastRunAt,
    DateTimeOffset? LastSuccessAt,
    string? LastError,
    long FilesWritten,
    long RowsWritten);

/// <summary>A manual or scheduled export request. Null datasets mean the configured ones; null bounds mean the whole closed history.</summary>
public sealed record UsageExportRequest(
    IReadOnlyList<UsageExportDataset>? Datasets = null,
    DateOnly? Since = null,
    DateOnly? Until = null,
    bool Force = false);

/// <summary>What one export run did.</summary>
public sealed record UsageExportResult(
    int DaysExported,
    int FilesWritten,
    long RowsWritten,
    IReadOnlyList<string> Errors);

/// <summary>What the administration screen and the status endpoint show: the status and the settings that decide whether the tenant is exported.</summary>
/// <param name="Enabled">The host switch <c>Billing:Export:Enabled</c>.</param>
/// <param name="ModuleEnabled">Whether the tenant enabled the export module.</param>
/// <param name="Datasets">The datasets the host exports.</param>
/// <param name="NextRunAt">The UTC instant of the next scheduled run, or null when the tenant is not exported (a past instant means the run is due).</param>
public sealed record UsageExportOverview(
    UsageExportStatus Status,
    bool Enabled,
    bool ModuleEnabled,
    IReadOnlyList<UsageExportDataset> Datasets,
    DateTimeOffset? NextRunAt);

/// <summary>Thrown by <c>IUsageExportService.RunAsync</c> when another run of the same tenant holds the lease.</summary>
public sealed class UsageExportInProgressException(string tenantId)
    : InvalidOperationException($"An export of tenant '{tenantId}' is already running.")
{
    /// <summary>The tenant the export belongs to.</summary>
    public string TenantId { get; } = tenantId;
}
