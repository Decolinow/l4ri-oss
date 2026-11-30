using Lari.AI.Extensions.Web.Status;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Status;

public sealed class DirectoryBackupStatusSourceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "lari-backup-status-" + Guid.NewGuid().ToString("N"));

    public DirectoryBackupStatusSourceTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private DirectoryBackupStatusSource Source(string? directory = null, string? pattern = null)
        => new(new StatusOptions
        {
            BackupDirectory = directory ?? _directory,
            BackupFilePattern = pattern ?? "lari-*.archive.gz"
        });

    private void Dump(string name, DateTime? modified = null)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllText(path, "x");
        if (modified is { } time)
        {
            File.SetLastWriteTimeUtc(path, time);
        }
    }

    [Fact]
    public async Task TheNewestDumpIsTakenFromTheFileName_NotTheModificationTime()
    {
        Dump("lari-20261124T030000Z.archive.gz", modified: new DateTime(2026, 11, 26, 9, 0, 0, DateTimeKind.Utc));
        Dump("lari-20261126T031702Z.archive.gz", modified: new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Dump("lari-20261125T030000Z.archive.gz");

        var observation = await Source().ObserveAsync(Ct);

        Assert.True(observation.Monitored);
        Assert.Equal(3, observation.FileCount);
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 3, 17, 2, TimeSpan.Zero), observation.LastBackupAt);
    }

    [Fact]
    public async Task AMalformedNameFallsBackToTheModificationTime()
    {
        var modified = new DateTime(2026, 11, 20, 12, 30, 0, DateTimeKind.Utc);
        Dump("lari-latest.archive.gz", modified);

        var observation = await Source().ObserveAsync(Ct);

        Assert.Equal(1, observation.FileCount);
        Assert.Equal(new DateTimeOffset(modified), observation.LastBackupAt);
    }

    [Fact]
    public async Task AnEmptyDirectoryIsMonitoredButHasNoBackup()
    {
        var observation = await Source().ObserveAsync(Ct);

        Assert.True(observation.Monitored);
        Assert.Null(observation.LastBackupAt);
        Assert.Equal(0, observation.FileCount);
    }

    [Fact]
    public async Task AMissingOrUnconfiguredDirectoryIsNotMonitored()
    {
        var missing = await Source(Path.Combine(_directory, "nope")).ObserveAsync(Ct);
        Assert.False(missing.Monitored);

        var unset = await new DirectoryBackupStatusSource(new StatusOptions()).ObserveAsync(Ct);
        Assert.False(unset.Monitored);
    }

    [Fact]
    public async Task APatternThatMatchesNothingFindsNoBackup_AndOtherFilesAreIgnored()
    {
        Dump("lari-20261126T031702Z.archive.gz");
        Dump("notes.txt");

        var observation = await Source(pattern: "other-*.tar").ObserveAsync(Ct);

        Assert.True(observation.Monitored);
        Assert.Equal(0, observation.FileCount);
        Assert.Null(observation.LastBackupAt);

        var matching = await Source().ObserveAsync(Ct);
        Assert.Equal(1, matching.FileCount);
    }

    [Fact]
    public void TimeFromName_ReadsTheStampAnywhereInTheName()
    {
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), DirectoryBackupStatusSource.TimeFromName("lari-20260102T030405Z.archive.gz"));
        Assert.Null(DirectoryBackupStatusSource.TimeFromName("lari-2026.archive.gz"));
        Assert.Null(DirectoryBackupStatusSource.TimeFromName("lari-20261399T250000Z.archive.gz"));
    }
}
