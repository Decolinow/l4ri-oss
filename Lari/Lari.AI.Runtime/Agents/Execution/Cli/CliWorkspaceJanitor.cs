using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Runtime.Shared.Files;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>
/// Removes attempt directories a previous process left behind. An attempt cleans up after itself in a
/// <c>finally</c>, but a crash, a kill or a lost node skips that, and the directory can hold generated
/// configuration. Every live attempt is bounded by the attempt timeout, so anything older than that plus a
/// margin cannot belong to a running attempt and is safe to remove at startup and periodically.
/// </summary>
public sealed class CliWorkspaceJanitor(CliAgentOptions options, ILogger<CliWorkspaceJanitor>? logger = null, ICliSessionStore? sessions = null) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(15);

    /// <summary>The directory that holds one private folder per attempt.</summary>
    public static string RootFor(CliAgentOptions options) =>
        options.WorkspaceRoot ?? Path.Combine(Path.GetTempPath(), "lari-cli-agents");

    /// <summary>Deletes attempt directories whose last write is older than <paramref name="maxAge"/>; returns how many.</summary>
    public static int Sweep(string root, TimeSpan maxAge, DateTimeOffset now, ILogger? logger = null)
    {
        if (!Directory.Exists(root)) return 0;
        var removed = 0;
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            // Only folders this feature creates (a 32-character hex attempt ID) are ever touched.
            var name = Path.GetFileName(directory);
            if (name.Length != 32 || !name.All(Uri.IsHexDigit)) continue;
            try
            {
                if (now - Directory.GetLastWriteTimeUtc(directory) <= maxAge) continue;
                // A directory another replica sweeping the same root removed first is already gone, not an error.
                if (SharedFolder.TryDeleteDirectory(directory, recursive: true)) removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning("Could not remove a stale CLI attempt directory: {Reason}", ex.GetType().Name);
            }
        }
        return removed;
    }

    /// <summary>
    /// Deletes session data under <c>sessions/</c> (a directory named by a 32-character hex id, or the sealed file
    /// <c>&lt;id&gt;.sealed</c>) that has not been written for <paramref name="maxAge"/>; returns how many sessions. The store
    /// has no list operation, so only age decides, and an entry with any other name is never touched.
    /// </summary>
    public static int SweepSessions(string root, TimeSpan maxAge, DateTimeOffset now, ILogger? logger = null, string? sessionsRoot = null)
    {
        var sessions = sessionsRoot ?? Path.Combine(root, "sessions");
        if (!Directory.Exists(sessions)) return 0;
        const string sealedSuffix = ".sealed";
        var newest = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var entry in Directory.EnumerateFileSystemEntries(sessions))
        {
            var name = Path.GetFileName(entry);
            var id = name.EndsWith(sealedSuffix, StringComparison.Ordinal) ? name[..^sealedSuffix.Length] : name;
            // A directory is never named like a sealed file, and a file never like a directory.
            if (id.Length != 32 || !id.All(Uri.IsHexDigit)) continue;
            if (name != id && !File.Exists(entry)) continue;
            DateTime written;
            try
            {
                written = File.GetAttributes(entry).HasFlag(FileAttributes.Directory)
                    ? Directory.GetLastWriteTimeUtc(entry) : File.GetLastWriteTimeUtc(entry);
            }
            catch (Exception ex) when (SharedFolder.IsAlreadyGone(ex))
            {
                // Another replica removed it between the listing and now.
                continue;
            }

            newest[id] = newest.TryGetValue(id, out var known) && known > written ? known : written;
        }

        var removed = 0;
        foreach (var (id, written) in newest)
        {
            if (now - written <= maxAge) continue;
            try
            {
                if (CliSessionVault.Delete(Path.Combine(sessions, id))) removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning("Could not remove a stale CLI session directory: {Reason}", ex.GetType().Name);
            }
        }
        return removed;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var maxAge = TimeSpan.FromSeconds(options.TimeoutSeconds) + TimeSpan.FromMinutes(5);
        // A session is only written while an attempt runs and when it is sealed, so it can be idle for its whole time to live.
        var resumeMinutes = options.Profiles.Where(profile => profile.Resume.Enabled).Select(profile => profile.Resume.TtlMinutes).DefaultIfEmpty(0).Max();
        var sessionMaxAge = TimeSpan.FromMinutes(Math.Max(60, resumeMinutes)) + TimeSpan.FromSeconds(options.TimeoutSeconds) + TimeSpan.FromMinutes(5);
        while (!stoppingToken.IsCancellationRequested)
        {
            var removed = Sweep(RootFor(options), maxAge, DateTimeOffset.UtcNow, logger);
            var removedSessions = SweepSessions(RootFor(options), sessionMaxAge, DateTimeOffset.UtcNow, logger, options.SessionsRoot);
            if (removedSessions > 0) logger?.LogInformation("Removed {Count} orphaned CLI session directories.", removedSessions);
            if (sessions is not null)
                foreach (var id in await sessions.RemoveExpiredAsync(stoppingToken))
                    CliSessionVault.Delete(CliSessionVault.SessionDirectory(options, id));
            if (removed > 0) logger?.LogInformation("Removed {Count} stale CLI attempt directories.", removed);
            try { await Task.Delay(SweepInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
