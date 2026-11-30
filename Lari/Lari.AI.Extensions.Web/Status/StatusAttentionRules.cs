using System.Globalization;
using Lari.AI.Core.Status.Domain;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>
/// The "Needs attention" rules for the data the host part carries: a probe that is down (critical) or degraded or slow (warning), and a
/// backup that is old (warning) or very old (critical) when it is monitored. Two things are deliberately not rules: approvals that
/// wait for a long time (no store aggregate of the oldest waiting time exists) and entity extraction being off (it is a choice).
/// The tenant rules (provider without a key, no provider, breached budget) live in <see cref="SystemStatusBuilder"/>. These rules read
/// the host part, so they reach only a caller that holds the platform permission.
/// </summary>
public static class StatusAttentionRules
{
    /// <summary>The link target of the attention items about dependencies (the Storage and health view).</summary>
    public const string StorageLink = "storage";

    /// <summary>
    /// Applies the host rules to the composed host part: <c>critical</c> for an unhealthy probe, <c>warning</c> for a degraded or slow (amber) one, and for a monitored backup <c>warning</c> above <c>BackupAmberHours</c> or <c>critical</c> above <c>BackupRedHours</c>.
    /// </summary>
    /// <param name="host">The host part; missing health, thresholds or backup data simply yield no item (default thresholds when absent).</param>
    /// <param name="now">The reference time for the age of the backup and of the last healthy probe.</param>
    /// <returns>The items, probes first then the backup.</returns>
    public static IReadOnlyList<StatusAttentionItem> ForHost(SystemStatusHost host, DateTimeOffset now)
    {
        var items = new List<StatusAttentionItem>();
        var thresholds = host.Thresholds ?? new StatusThresholds();
        foreach (var probe in host.Health?.Items ?? [])
        {
            switch (probe.State)
            {
                case "unhealthy":
                    items.Add(new StatusAttentionItem(
                        "critical", "dependency-down", $"{probe.DisplayName} is not reachable", LastHealthy(probe, now), StorageLink));
                    break;
                case "degraded":
                    items.Add(new StatusAttentionItem(
                        "warning", "dependency-degraded", $"{probe.DisplayName} is degraded", LastHealthy(probe, now), StorageLink));
                    break;
                case "healthy" when probe.Severity == "amber":
                    items.Add(new StatusAttentionItem(
                        "warning", "dependency-degraded", $"{probe.DisplayName} is slow",
                        $"Answered in {probe.LatencyMs} ms (amber above {thresholds.LatencyAmberMs} ms).", StorageLink));
                    break;
            }
        }

        if (host.Backup is { Monitored: true, LastBackupAt: { } last } backup)
        {
            var age = now - last;
            var hours = Math.Max(0d, age.TotalHours);
            if (hours > thresholds.BackupRedHours)
            {
                items.Add(new StatusAttentionItem(
                    "critical", "backup-very-old", "The last backup is very old",
                    $"{Describe(age)} ago (critical above {thresholds.BackupRedHours} hours). {backup.FileCount} dump(s) found.", null));
            }
            else if (hours > thresholds.BackupAmberHours)
            {
                items.Add(new StatusAttentionItem(
                    "warning", "backup-old", "The last backup is old",
                    $"{Describe(age)} ago (amber above {thresholds.BackupAmberHours} hours). {backup.FileCount} dump(s) found.", null));
            }
        }

        return items;
    }

    private static string LastHealthy(SystemStatusHealthItem probe, DateTimeOffset now)
        => probe.LastHealthyAt is { } at
            ? $"Last healthy {Describe(now - at)} ago (since this process started)."
            : "Not seen healthy since this process started.";

    /// <summary>"12 minutes", "3 hours", "2 days": the largest whole unit.</summary>
    internal static string Describe(TimeSpan span)
    {
        var inv = CultureInfo.InvariantCulture;
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalMinutes < 1) return "less than a minute";
        if (span.TotalHours < 1) return Unit((int)span.TotalMinutes, "minute");
        if (span.TotalDays < 1) return Unit((int)span.TotalHours, "hour");
        return Unit((int)span.TotalDays, "day");

        string Unit(int value, string name) => string.Create(inv, $"{value} {name}{(value == 1 ? string.Empty : "s")}");
    }
}
