using System.Diagnostics;
using System.IO.Enumeration;
using Lari.AI.Core.Status.Domain;
using Lari.AI.Core.Status.Ports;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Agents.Files;
using Lari.AI.Storage.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>One local-only area: a usage whose files must sit on the host disk, the directory that holds them and the volume label it shows.</summary>
/// <param name="Usage">The storage usage (<c>agent-files</c>, <c>tool-output</c>, <c>cli-workspace</c>, <c>cli-sessions</c>).</param>
/// <param name="Path">The absolute directory. It is read, never returned: the answer names the usage and the volume only.</param>
/// <param name="Volume">The mount label shown instead of a path (<c>workspace</c> or <c>cli</c>).</param>
/// <param name="ExcludedTopFolders">Folders directly under <paramref name="Path"/> that another area counts.</param>
public sealed record DiskArea(string Usage, string Path, string Volume, IReadOnlyList<string> ExcludedTopFolders);

/// <summary>Total and free bytes of a volume.</summary>
public sealed record DriveSpace(long TotalBytes, long FreeBytes);

/// <summary>
/// The disk card of the Storage and health view (host scope only): for the four local-only areas of <see cref="StorageUsages.Known"/>
/// (<c>agent-files</c>, <c>tool-output</c>, <c>cli-workspace</c>, <c>cli-sessions</c>) the files and bytes by a bounded walk (at most
/// <see cref="DefaultMaxFiles"/> files or <see cref="DefaultMaxWalk"/> per area, then "truncated"), and for each volume the total and free
/// bytes. Free space under the amber threshold (15 percent by default) turns the card amber and under the red threshold (5 percent) red.
/// The answer names the usage and a mount label (<c>workspace</c>, <c>cli</c>), never a path.
/// </summary>
public sealed class DiskStorageStatisticsSource : IStorageStatisticsSource
{
    /// <summary>Files counted per area before the walk stops and the area is reported as truncated (200,000).</summary>
    public const int DefaultMaxFiles = 200_000;

    /// <summary>Time one area may be walked before the walk stops and the area is reported as truncated (5 seconds).</summary>
    public static readonly TimeSpan DefaultMaxWalk = TimeSpan.FromSeconds(5);

    private readonly Func<IReadOnlyList<DiskArea>> _areas;
    private readonly Func<string, DriveSpace?> _drive;
    private readonly int _maxFiles;
    private readonly TimeSpan _maxWalk;

    /// <summary>The source as the host registers it: the areas come from the agent workspace and the CLI agent options, when the host has them.</summary>
    public DiskStorageStatisticsSource(IServiceProvider services)
        : this(() => AreasOf(services), ReadDrive, DefaultMaxFiles, DefaultMaxWalk)
    {
    }

    internal DiskStorageStatisticsSource(
        Func<IReadOnlyList<DiskArea>> areas, Func<string, DriveSpace?>? drive = null, int maxFiles = DefaultMaxFiles, TimeSpan? maxWalk = null)
    {
        _areas = areas;
        _drive = drive ?? ReadDrive;
        _maxFiles = maxFiles;
        _maxWalk = maxWalk ?? DefaultMaxWalk;
    }

    /// <summary>The card key, <c>disk</c>.</summary>
    public string Key => "disk";

    /// <summary>The card title, <c>Local disk</c>.</summary>
    public string DisplayName => "Local disk";

    /// <summary>
    /// Measures the local areas and volumes. Without <see cref="StorageStatisticsContext.IncludeHost"/> it returns an empty ok card with no figures; with no areas on this host it reports <c>NotConfigured</c>.
    /// The walks run synchronously on the calling thread; the card is amber or red from the worst free-space percentage among the volumes against the thresholds of the context.
    /// </summary>
    /// <param name="context">Who asks and the thresholds (<c>VolumeFreeAmberPercent</c>, <c>VolumeFreeRedPercent</c>).</param>
    /// <param name="cancellationToken">Checked between areas and between files.</param>
    /// <returns>The card of the host scope.</returns>
    public ValueTask<StorageSourceStatistics> CollectAsync(StorageStatisticsContext context, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        if (!context.IncludeHost)
        {
            return ValueTask.FromResult(new StorageSourceStatistics(Key, DisplayName, StorageSourceState.Ok, StatusSeverity.Ok, [], null, [], null, 0));
        }

        var areas = _areas();
        if (areas.Count == 0)
        {
            return ValueTask.FromResult(StorageSourceStatistics.Without(
                Key, DisplayName, StorageSourceState.NotConfigured, "This host has no local areas to measure.", StatusSeverity.Ok, clock.ElapsedMilliseconds));
        }

        var areaRows = new List<IReadOnlyDictionary<string, object?>>();
        long files = 0, bytes = 0;
        var anyTruncated = false;
        foreach (var area in areas)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (areaFiles, areaBytes, truncated, exists) = Walk(area, cancellationToken);
            files += areaFiles;
            bytes += areaBytes;
            anyTruncated |= truncated;
            areaRows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["usage"] = area.Usage,
                ["volume"] = area.Volume,
                ["files"] = areaFiles,
                ["bytes"] = areaBytes,
                ["status"] = !exists ? "not created yet" : truncated ? "truncated" : "counted"
            });
        }

        // One row per volume label; the space is read once per label, from the first area that has it.
        var volumeRows = new List<IReadOnlyDictionary<string, object?>>();
        var severity = StatusSeverity.Ok;
        StorageLimit? limit = null;
        double worstFreePercent = double.MaxValue;
        foreach (var group in areas.GroupBy(area => area.Volume, StringComparer.Ordinal))
        {
            var space = group.Select(area => _drive(area.Path)).FirstOrDefault(found => found is { TotalBytes: > 0 });
            if (space is null)
            {
                volumeRows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["volume"] = group.Key, ["total"] = null, ["free"] = null, ["freePercent"] = null, ["status"] = "not available"
                });
                continue;
            }

            var freePercent = space.FreeBytes * 100d / space.TotalBytes;
            var rowSeverity = freePercent < context.Thresholds.VolumeFreeRedPercent
                ? StatusSeverity.Red
                : freePercent < context.Thresholds.VolumeFreeAmberPercent ? StatusSeverity.Amber : StatusSeverity.Ok;
            volumeRows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["volume"] = group.Key,
                ["total"] = space.TotalBytes,
                ["free"] = space.FreeBytes,
                ["freePercent"] = Math.Round(freePercent, 1),
                ["status"] = rowSeverity switch { StatusSeverity.Red => "almost full", StatusSeverity.Amber => "low", _ => "ok" }
            });
            if (rowSeverity > severity)
            {
                severity = rowSeverity;
            }

            if (freePercent < worstFreePercent)
            {
                worstFreePercent = freePercent;
                limit = new StorageLimit($"Volume {group.Key}", space.TotalBytes - space.FreeBytes, space.TotalBytes, StorageUnit.Bytes);
            }
        }

        var tables = new List<StorageTable>
        {
            new("areas", "Areas",
                [
                    new StorageColumn("usage", "Usage", null),
                    new StorageColumn("volume", "Volume", null),
                    new StorageColumn("files", "Files", StorageUnit.Count),
                    new StorageColumn("bytes", "Size", StorageUnit.Bytes),
                    new StorageColumn("status", "Walk", null)
                ],
                areaRows, anyTruncated, StatusScope.Host),
            new("volumes", "Volumes",
                [
                    new StorageColumn("volume", "Volume", null),
                    new StorageColumn("total", "Total", StorageUnit.Bytes),
                    new StorageColumn("free", "Free", StorageUnit.Bytes),
                    new StorageColumn("freePercent", "Free", StorageUnit.Percent),
                    new StorageColumn("status", "State", null)
                ],
                volumeRows, Truncated: false, StatusScope.Host)
        };
        IReadOnlyList<StorageMetric> totals =
        [
            new StorageMetric("files", "Files", files, StorageUnit.Count, StatusScope.Host),
            new StorageMetric("bytes", "Size", bytes, StorageUnit.Bytes, StatusScope.Host)
        ];
        var note = anyTruncated
            ? $"A walk stops after {_maxFiles:N0} files or {_maxWalk.TotalSeconds:0} seconds; the figures of a truncated area are lower bounds."
            : null;
        return ValueTask.FromResult(new StorageSourceStatistics(
            Key, DisplayName, StorageSourceState.Ok, severity, totals, limit, tables, note, clock.ElapsedMilliseconds));
    }

    /// <summary>
    /// Counts the files of an area in one enumeration (the length comes with the directory entry, so no file is opened). Symbolic links are
    /// not followed, the folders another area counts are not entered, and the walk stops at the file cap or the time cap.
    /// </summary>
    private (long Files, long Bytes, bool Truncated, bool Exists) Walk(DiskArea area, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(area.Path))
        {
            return (0, 0, false, false);
        }

        var root = System.IO.Path.GetFullPath(area.Path);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
            ReturnSpecialDirectories = false
        };
        var excluded = new HashSet<string>(area.ExcludedTopFolders, StringComparer.OrdinalIgnoreCase);
        var entries = new FileSystemEnumerable<long>(root, (ref FileSystemEntry entry) => entry.IsDirectory ? -1L : entry.Length, options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = (ref FileSystemEntry entry) =>
                excluded.Count == 0
                || !entry.IsDirectory
                || !entry.Directory.Equals(root.AsSpan().TrimEnd(System.IO.Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                || !excluded.Contains(entry.FileName.ToString())
        };

        var started = Stopwatch.StartNew();
        long files = 0, bytes = 0;
        foreach (var length in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (files >= _maxFiles || started.Elapsed > _maxWalk)
            {
                return (files, bytes, true, true);
            }

            files++;
            bytes += length;
        }

        return (files, bytes, false, true);
    }

    private static DriveSpace? ReadDrive(string path)
    {
        try
        {
            var drive = new DriveInfo(path);
            return new DriveSpace(drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The areas this host has: the agent workspace, the tool output under it, and the CLI agent directories when CLI agents are configured.</summary>
    private static IReadOnlyList<DiskArea> AreasOf(IServiceProvider services)
    {
        var areas = new List<DiskArea>();
        var cli = services.GetService<CliAgentOptions>();
        // With a shared SessionsRoot the sealed sessions can sit under the workspace volume; they are counted as their own area there too.
        var sessionsRoot = cli is null ? null : CliSessionVault.SessionsRoot(cli);
        var workspace = services.GetService<IAgentWorkspaceDirectory>();
        if (workspace is not null)
        {
            var root = workspace.RootDirectory;
            // Tool output lives under the workspace, in .lari-temp/tool-output: it is counted as its own area, so the workspace skips .lari-temp.
            areas.Add(new DiskArea(StorageUsages.AgentFiles, root, "workspace", [".lari-temp", .. TopFolderUnder(root, sessionsRoot)]));
            areas.Add(new DiskArea(StorageUsages.ToolOutput, System.IO.Path.Combine(root, ".lari-temp", "tool-output"), "workspace", []));
        }

        if (cli is not null)
        {
            var cliRoot = CliWorkspaceJanitor.RootFor(cli);
            // The sessions folder is the shared volume's when SessionsRoot is set, and then it is not on the "cli" volume at all.
            var sessionsVolume = sessionsRoot is not null && TopFolderUnder(cliRoot, sessionsRoot).Count == 0 && cli.SessionsRoot is not null
                ? "workspace" : "cli";
            areas.Add(new DiskArea(StorageUsages.CliWorkspace, cliRoot, "cli", [.. TopFolderUnder(cliRoot, sessionsRoot)]));
            areas.Add(new DiskArea(StorageUsages.CliSessions, sessionsRoot!, sessionsVolume, []));
        }

        return areas;
    }

    /// <summary>The folder directly under <paramref name="parent"/> that holds <paramref name="child"/>, or nothing when it is not inside it.</summary>
    private static IReadOnlyList<string> TopFolderUnder(string parent, string? child)
    {
        if (child is null) return [];
        var relative = System.IO.Path.GetRelativePath(parent, child);
        if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || System.IO.Path.IsPathRooted(relative)) return [];
        return [relative.Split(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)[0]];
    }
}
