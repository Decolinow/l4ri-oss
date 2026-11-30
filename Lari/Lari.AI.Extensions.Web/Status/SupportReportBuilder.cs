using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>
/// The text an administrator pastes into a support request: the build, the card values, the health rows, the thresholds and the
/// attention list of the caller's own view (the tenant part, plus the host part for a caller that holds the platform permission).
/// A secret cannot enter it by construction: every field of the answer is a typed value that carries no secret, and an endpoint is
/// already reduced to a host name. A final pass replaces anything that still looks like a credential, as a second guard.
/// </summary>
public static partial class SupportReportBuilder
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>Renders the report as Markdown (host sections only when the report carries them) and finishes with a redaction pass that replaces anything that looks like a credential.</summary>
    /// <param name="report">The caller's status report.</param>
    /// <returns>The Markdown text.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="report"/> is null.</exception>
    public static string Build(SystemStatusReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var text = new StringBuilder();
        text.AppendLine("# System status report");
        text.AppendLine();
        text.AppendLine($"Generated at: {Time(report.GeneratedAt)}");
        if (report.Host is { } build)
        {
            text.AppendLine($"Build: {build.Build.Version}");
            text.AppendLine($"Process started: {(build.Build.StartedAt is { } started ? Time(started) : "unknown")}");
        }

        text.AppendLine();
        text.AppendLine("## Needs attention");
        if (report.Attention.Count == 0)
        {
            text.AppendLine("- Nothing needs attention.");
        }

        foreach (var item in report.Attention)
        {
            text.AppendLine($"- [{item.Severity}] {item.Title} ({item.Code}): {item.Detail}");
        }

        text.AppendLine();
        text.AppendLine("## Providers");
        var providers = report.Providers;
        text.AppendLine($"- Registered: {providers.Registered}, enabled: {providers.Enabled}, configured: {providers.Configured}, enabled without configuration: {providers.EnabledWithoutConfiguration}");
        text.AppendLine($"- Default agent provider: {providers.DefaultAgentProviderName ?? providers.DefaultAgentProvider ?? "none"}"
            + (providers.DefaultAgentModel is { } model ? $" ({model})" : string.Empty));

        text.AppendLine();
        text.AppendLine("## Stores");
        text.AppendLine($"- Vector store: {report.VectorStore.Active ?? "none"} (available: {Join(report.VectorStore.Available)})");
        text.AppendLine($"- Graph store: {report.GraphStore.Active ?? "none"} (available: {Join(report.GraphStore.Available)})");

        text.AppendLine();
        text.AppendLine("## Budgets and approvals");
        text.AppendLine(report.Budgets is { } budgets
            ? $"- Budgets: {budgets.Active} active, {budgets.Breached} breached"
            : "- Budgets: not available");
        if (report.Approvals is { } approvals)
        {
            text.AppendLine($"- Pending approvals: {approvals.PendingApprovals}");
            text.AppendLine($"- Background actions: {approvals.BackgroundPending} waiting for approval, {approvals.BackgroundApproved} queued, {approvals.BackgroundRunning} running");
        }

        if (report.Host is { } host)
        {
            AppendHost(text, host);
        }
        else
        {
            text.AppendLine();
            text.AppendLine("## Host");
            text.AppendLine("- Withheld: the caller does not hold the platform permission.");
        }

        if (report.Unavailable.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("## Not available");
            foreach (var item in report.Unavailable)
            {
                text.AppendLine($"- {item.Key}: {item.Reason}");
            }
        }

        return Redact(text.ToString());
    }

    private static void AppendHost(StringBuilder text, SystemStatusHost host)
    {
        text.AppendLine();
        text.AppendLine("## Host");
        text.AppendLine($"- Persistence: {host.Persistence.DisplayName} ({(host.Persistence.IsDurable ? "durable" : "not durable")})");
        text.AppendLine($"- Object storage provider: {host.StorageProvider}");
        text.AppendLine($"- Entity extraction: {(host.EntityExtractionEnabled ? "on" : "off")}"
            + (host.Extraction is { } e ? $" (batch {e.BatchSize}, up to {e.MaxEntitiesPerChunk} entities per chunk, minimum {e.MinChunkCharacters} characters, minimum {e.MinMentions} mentions)" : string.Empty));
        text.AppendLine($"- Telemetry: {(host.Telemetry.Enabled ? "on" : "off")}, OTLP host: {host.Telemetry.OtlpHost ?? "none"}, Loki host: {host.Telemetry.LokiHost ?? "none"}, metrics scrape: {(host.Telemetry.ScrapeEnabled ? "on" : "off")}");
        text.AppendLine($"- Remote MCP hosts allowed: {host.Mcp.AllowedHostCount}");

        if (host.Health is { } health)
        {
            text.AppendLine();
            text.AppendLine($"## Health (probed every {health.ProbesRunEverySeconds} s; last healthy is since this process started)");
            text.AppendLine("| Service | State | Latency | Last healthy | Detail |");
            text.AppendLine("| --- | --- | --- | --- | --- |");
            foreach (var item in health.Items)
            {
                text.AppendLine(string.Create(Inv,
                    $"| {item.DisplayName} | {item.State} ({item.Severity}) | {(item.LatencyMs is { } ms ? $"{ms} ms" : "-")} | {(item.LastHealthyAt is { } at ? Time(at) : "-")} | {item.Detail ?? "-"} |"));
            }
        }

        if (host.Backup is { } backup)
        {
            text.AppendLine();
            text.AppendLine("## Backup");
            text.AppendLine(!backup.Monitored
                ? "- Not monitored"
                : backup.LastBackupAt is { } last
                    ? $"- Last backup: {Time(last)} ({backup.AgeHours?.ToString("0.#", Inv)} hours ago), {backup.FileCount} dump(s), {backup.Severity}"
                    : "- Monitored, no backup found");
        }

        if (host.Limits is { } limits)
        {
            text.AppendLine();
            text.AppendLine("## Limits");
            text.AppendLine($"- Rate limiting: {(limits.RateLimitingEnabled ? "on" : "off")} ({limits.RunsPermitPerMinute} run starts and {limits.AuthPermitPerMinute} sign-in requests per minute)");
            text.AppendLine($"- Per run: {limits.MaxIterations} iterations, {limits.MaxToolCalls} tool calls, delegation depth {limits.MaxDelegationDepth}, {limits.MaxParallelToolCalls} parallel tool calls");
            text.AppendLine($"- Durations: run {Seconds(limits.MaxExecutionDurationSeconds)}, tool call {Seconds(limits.MaxIndividualToolDurationSeconds)}, model stream idle {Seconds(limits.ModelStreamIdleTimeoutSeconds)}");
        }

        if (host.Retention is { Count: > 0 } retention)
        {
            text.AppendLine();
            text.AppendLine("## Retention");
            foreach (var row in retention)
            {
                text.AppendLine($"- {row.Label}: {(row.Seconds is { } seconds ? Seconds(seconds) : "off")} ({row.Source})");
            }
        }

        if (host.Thresholds is { } thresholds)
        {
            text.AppendLine();
            text.AppendLine("## Thresholds");
            text.AppendLine($"- Latency amber above {thresholds.LatencyAmberMs} ms");
            text.AppendLine($"- Volume free space amber below {thresholds.VolumeFreeAmberPercent} percent, red below {thresholds.VolumeFreeRedPercent} percent");
            text.AppendLine($"- Redis memory amber above {thresholds.RedisMemoryAmberPercent} percent");
            text.AppendLine($"- Backup amber above {thresholds.BackupAmberHours} hours, red above {thresholds.BackupRedHours} hours");
        }
    }

    private static string Join(IReadOnlyList<string> values) => values.Count == 0 ? "none" : string.Join(", ", values);

    private static string Time(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", Inv);

    private static string Seconds(long seconds) => seconds <= 0 ? "no limit" : StatusAttentionRules.Describe(TimeSpan.FromSeconds(seconds));

    /// <summary>The second guard: anything that still looks like a credential is replaced.</summary>
    internal static string Redact(string text)
    {
        text = UrlCredentials().Replace(text, "://[redacted]@");
        text = Bearer().Replace(text, "Bearer [redacted]");
        text = Assignment().Replace(text, "${name}=[redacted]");
        return KeyShapes().Replace(text, "[redacted]");
    }

    [GeneratedRegex(@"://[^/\s:@]+:[^/\s@]+@")]
    private static partial Regex UrlCredentials();

    [GeneratedRegex(@"(?i)\bbearer\s+[A-Za-z0-9._~+/=-]{6,}")]
    private static partial Regex Bearer();

    [GeneratedRegex(@"(?i)\b(?<name>password|passwd|pwd|secret|token|api[-_]?key|access[-_]?key|authorization)\s*[=:]\s*[^\s,;|]+")]
    private static partial Regex Assignment();

    [GeneratedRegex(@"\b(?:sk|pk|rk|xox[bap]|ghp|gho|AKIA)[-_A-Za-z0-9]{12,}\b")]
    private static partial Regex KeyShapes();
}
