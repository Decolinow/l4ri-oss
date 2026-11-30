using Lari.AI.Core.Status.Domain;
using Microsoft.Extensions.Configuration;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>
/// The <c>System:Status:*</c> settings (environment <c>System__Status__*</c>): the background probes, the timeouts and caches of the
/// status call, the optional Prometheus and backup sources and the thresholds. Out-of-range values are clamped, never rejected.
/// </summary>
public sealed class StatusOptions
{
    /// <summary>The configuration section, <c>System:Status</c>.</summary>
    public const string SectionName = "System:Status";

    /// <summary>Smallest accepted <see cref="ProbePeriodSeconds"/> (5).</summary>
    public const int MinProbePeriodSeconds = 5;
    /// <summary>Largest accepted <see cref="ProbePeriodSeconds"/> (300).</summary>
    public const int MaxProbePeriodSeconds = 300;

    /// <summary>Period of the background probes, 5 to 300 seconds.</summary>
    public int ProbePeriodSeconds { get; init; } = 15;

    /// <summary>Timeout of one probe.</summary>
    public int ProbeTimeoutSeconds { get; init; } = 3;

    /// <summary>Timeout of one contributor of the status call.</summary>
    public int ContributorTimeoutSeconds { get; init; } = 3;

    /// <summary>Cache of the tenant part and of the host part of the answer.</summary>
    public int CacheSeconds { get; init; } = 15;

    /// <summary>Base URL of the Prometheus to probe (<c>/-/ready</c>); empty means no Prometheus row.</summary>
    public string? PrometheusUrl { get; init; }

    /// <summary>Read-only directory that holds the dumps; empty means "Not monitored".</summary>
    public string? BackupDirectory { get; init; }

    /// <summary>File pattern of a dump (the name the Compose service, the Helm CronJob and <c>scripts/backup-mongo.sh</c> write).</summary>
    public string BackupFilePattern { get; init; } = "lari-*.archive.gz";

    /// <summary>Timeout of one storage statistics source (the Storage and health view).</summary>
    public int StorageSourceTimeoutSeconds { get; init; } = 10;

    /// <summary>Cache of the storage statistics, per part and per tenant; the refresh action recomputes sooner.</summary>
    public int StorageCacheSeconds { get; init; } = 600;

    /// <summary>The refresh of the storage statistics is accepted once per this many seconds, per part and per tenant.</summary>
    public int StorageRefreshIntervalSeconds { get; init; } = 60;

    /// <summary>Objects an object storage listing counts before it stops and reports "truncated".</summary>
    public int ObjectListingMaxObjects { get; init; } = DefaultObjectListingMaxObjects;

    /// <summary>Default of <see cref="ObjectListingMaxObjects"/> (100,000).</summary>
    public const int DefaultObjectListingMaxObjects = 100_000;

    /// <summary>The amber and red thresholds (<c>System:Status:Thresholds:*</c>: <c>LatencyAmberMs</c> 500, <c>VolumeFreeAmberPercent</c> 15, <c>VolumeFreeRedPercent</c> 5, <c>RedisMemoryAmberPercent</c> 80, <c>BackupAmberHours</c> 24, <c>BackupRedHours</c> 168); each value is clamped to its range.</summary>
    public StatusThresholds Thresholds { get; init; } = new();

    /// <summary>
    /// Reads the <c>System:Status</c> section. A missing value takes its default; a value outside its range is clamped (seconds and hours to at least 1, percentages to 0 to 100, the probe period to 5 to 300), never rejected. The Prometheus URL is read from <c>Probes:PrometheusUrl</c>, the backup source from <c>Backup:Directory</c> and <c>Backup:FilePattern</c>.
    /// </summary>
    /// <param name="configuration">The host configuration.</param>
    /// <returns>The options.</returns>
    public static StatusOptions Read(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var thresholds = section.GetSection("Thresholds");
        var defaults = new StatusThresholds();
        var backupPattern = section["Backup:FilePattern"];
        return new StatusOptions
        {
            ProbePeriodSeconds = Math.Clamp(section.GetValue("ProbePeriodSeconds", 15), MinProbePeriodSeconds, MaxProbePeriodSeconds),
            ProbeTimeoutSeconds = Math.Max(1, section.GetValue("ProbeTimeoutSeconds", 3)),
            ContributorTimeoutSeconds = Math.Max(1, section.GetValue("ContributorTimeoutSeconds", 3)),
            CacheSeconds = Math.Max(1, section.GetValue("CacheSeconds", 15)),
            StorageSourceTimeoutSeconds = Math.Max(1, section.GetValue("StorageSourceTimeoutSeconds", 10)),
            StorageCacheSeconds = Math.Max(1, section.GetValue("StorageCacheSeconds", 600)),
            StorageRefreshIntervalSeconds = Math.Max(1, section.GetValue("StorageRefreshIntervalSeconds", 60)),
            ObjectListingMaxObjects = Math.Max(1, section.GetValue("ObjectListingMaxObjects", DefaultObjectListingMaxObjects)),
            PrometheusUrl = NullIfBlank(section["Probes:PrometheusUrl"]),
            BackupDirectory = NullIfBlank(section["Backup:Directory"]),
            BackupFilePattern = string.IsNullOrWhiteSpace(backupPattern) ? "lari-*.archive.gz" : backupPattern.Trim(),
            Thresholds = new StatusThresholds(
                Math.Max(1, thresholds.GetValue("LatencyAmberMs", defaults.LatencyAmberMs)),
                Math.Clamp(thresholds.GetValue("VolumeFreeAmberPercent", defaults.VolumeFreeAmberPercent), 0, 100),
                Math.Clamp(thresholds.GetValue("VolumeFreeRedPercent", defaults.VolumeFreeRedPercent), 0, 100),
                Math.Clamp(thresholds.GetValue("RedisMemoryAmberPercent", defaults.RedisMemoryAmberPercent), 1, 100),
                Math.Max(1, thresholds.GetValue("BackupAmberHours", defaults.BackupAmberHours)),
                Math.Max(1, thresholds.GetValue("BackupRedHours", defaults.BackupRedHours)))
        };
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
