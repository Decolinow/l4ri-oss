using System.Globalization;
using System.Text.RegularExpressions;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>What a backup source found: whether it can see backups at all, the newest one and how many there are.</summary>
public sealed record BackupObservation(bool Monitored, DateTimeOffset? LastBackupAt, int FileCount);

/// <summary>Where the System status screen learns about the last backup. One implementation today: a read-only directory.</summary>
public interface IBackupStatusSource
{
    /// <summary>Looks at the backups now.</summary>
    /// <param name="cancellationToken">Aborts the observation.</param>
    /// <returns>What was found; <see cref="BackupObservation.Monitored"/> is false when the source cannot see any backup location.</returns>
    ValueTask<BackupObservation> ObserveAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Lists <c>System:Status:Backup:FilePattern</c> (default <c>lari-*.archive.gz</c>, the name the Compose service, the Helm CronJob and
/// <c>scripts/backup-mongo.sh</c> write) in <c>System:Status:Backup:Directory</c>. The time of a dump is read from its name
/// (<c>lari-YYYYMMDDTHHMMSSZ</c>, UTC) and falls back to the modification time. With no directory configured, or a directory that
/// does not exist (the volume is not mounted), the backup is not monitored.
/// </summary>
public sealed partial class DirectoryBackupStatusSource(StatusOptions options) : IBackupStatusSource
{
    /// <summary>
    /// Enumerates the top level of the configured directory (no recursion) for files matching the pattern and returns the newest dump time and the count.
    /// Not monitored (and no file access) when no directory is configured or it does not exist. Synchronous; honours cancellation between files.
    /// </summary>
    /// <param name="cancellationToken">Checked once per file.</param>
    /// <returns>The observation; a monitored directory with no match has a null <see cref="BackupObservation.LastBackupAt"/>.</returns>
    public ValueTask<BackupObservation> ObserveAsync(CancellationToken cancellationToken)
    {
        var directory = options.BackupDirectory;
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return ValueTask.FromResult(new BackupObservation(false, null, 0));
        }

        DateTimeOffset? newest = null;
        var count = 0;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles(options.BackupFilePattern, SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            count++;
            var at = TimeFromName(file.Name) ?? new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero);
            if (newest is null || at > newest)
            {
                newest = at;
            }
        }

        return ValueTask.FromResult(new BackupObservation(true, newest, count));
    }

    /// <summary>The UTC time in a dump name such as <c>lari-20261126T031702Z.archive.gz</c>; null when the name carries none.</summary>
    internal static DateTimeOffset? TimeFromName(string fileName)
    {
        var match = StampPattern().Match(fileName);
        return match.Success
            && DateTimeOffset.TryParseExact(
                match.Value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
            ? at
            : null;
    }

    [GeneratedRegex(@"\d{8}T\d{6}Z")]
    private static partial Regex StampPattern();
}
