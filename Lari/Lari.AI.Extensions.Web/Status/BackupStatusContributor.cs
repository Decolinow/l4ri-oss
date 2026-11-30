using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>
/// The last backup, with a severity from the thresholds: older than <c>BackupAmberHours</c> is amber, older than <c>BackupRedHours</c>
/// is red. A backup that is not monitored, or a monitored directory with no dump yet, has no severity (unknown).
/// </summary>
public sealed class BackupStatusContributor(IBackupStatusSource source) : ISystemStatusContributor
{
    /// <summary>The key of this contributor's section (<c>backup</c>) in the status answer.</summary>
    public const string SectionKey = "backup";

    /// <inheritdoc/>
    public string Key => SectionKey;

    /// <inheritdoc/>
    /// <remarks>Host scope: only for a caller with the platform permission.</remarks>
    public StatusScope Scope => StatusScope.Host;

    /// <inheritdoc/>
    /// <remarks>The data is a <see cref="SystemStatusBackup"/>. Severity is red when the newest dump is older than <c>BackupRedHours</c>, amber when older than <c>BackupAmberHours</c>, otherwise ok; unknown when the backup is not monitored or no dump was found.</remarks>
    public async ValueTask<StatusSection> CollectAsync(StatusContext context, CancellationToken cancellationToken)
    {
        var observation = await source.ObserveAsync(cancellationToken);
        if (!observation.Monitored)
        {
            return new StatusSection(Key, StatusSeverity.Unknown, "Not monitored", NotMonitored, []);
        }

        if (observation.LastBackupAt is not { } last)
        {
            return new StatusSection(
                Key, StatusSeverity.Unknown, "No backup found",
                new SystemStatusBackup(true, null, null, observation.FileCount, StatusSeverity.Unknown.ToWire()), []);
        }

        var age = Math.Max(0d, (context.Now - last).TotalHours);
        var severity = age > context.Thresholds.BackupRedHours ? StatusSeverity.Red
            : age > context.Thresholds.BackupAmberHours ? StatusSeverity.Amber
            : StatusSeverity.Ok;
        return new StatusSection(
            Key, severity, null,
            new SystemStatusBackup(true, last, Math.Round(age, 1), observation.FileCount, severity.ToWire()), []);
    }

    private static SystemStatusBackup NotMonitored => new(false, null, null, 0, StatusSeverity.Unknown.ToWire());
}
