using System.Diagnostics.Metrics;
using Lari.AI.Core.Status.Domain;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>One row of the health table. <c>State</c> is healthy, degraded, unhealthy or unknown; <c>Severity</c> is ok, amber, red or unknown.</summary>
public sealed record SystemStatusHealthItem(
    string Name,
    string DisplayName,
    string State,
    string Severity,
    long? LatencyMs,
    DateTimeOffset? LastHealthyAt,
    DateTimeOffset? LastCheckedAt,
    string? Detail);

/// <summary>The health table of the host section: how often the probes run and one row per probe.</summary>
/// <param name="ProbesRunEverySeconds">The probe period in seconds (<c>System:Status:ProbePeriodSeconds</c>, 5 to 300).</param>
/// <param name="LastHealthyIsSinceProcessStart">Always true today: the last-healthy times are kept in memory by this replica and reset on restart.</param>
/// <param name="Items">One row per registered status check, in registration order.</param>
public sealed record SystemStatusHealth(
    int ProbesRunEverySeconds,
    bool LastHealthyIsSinceProcessStart,
    IReadOnlyList<SystemStatusHealthItem> Items);

/// <summary>
/// Keeps the outcome of the background probes (health checks tagged <c>status</c>) in memory: state, latency, the time of the last
/// probe and the last time the dependency was seen healthy by this process. The status call reads it and never probes, so the
/// load on the services does not depend on how many screens are open. It resets on restart and is per replica.
/// </summary>
public sealed class StatusProbeTracker : IDisposable
{
    /// <summary>The health-check tag (<c>status</c>) that marks a check as a background status probe; the publisher only runs checks that carry it.</summary>
    public const string Tag = "status";

    /// <summary>The dependencies the gauges name: a fixed set, so the <c>dependency</c> label has eight values at most.</summary>
    public static readonly IReadOnlyList<string> MetricDependencies =
        ["mongodb", "postgresql", "redis", "qdrant", "neo4j", "storage", "loki", "prometheus"];

    private readonly IOptions<HealthCheckServiceOptions> health;
    private readonly StatusOptions options;
    private readonly TimeProvider clock;
    private readonly Meter? _ownedMeter;

    /// <param name="health">The health check registrations whose probes are tracked (those tagged for the status page).</param>
    /// <param name="options">The status options; the latency thresholds decide the severity of a probe.</param>
    /// <param name="clock">The clock that stamps and ages probe results.</param>
    /// <param name="meter">
    /// The meter of the gauges <c>lari.dependency.up</c> (1 while the last probe answered healthy or degraded, 0 when it was unhealthy) and
    /// <c>lari.dependency.probe.duration</c> (seconds the last probe took). They read what the background probes already measured, never a
    /// new probe, and a dependency that has not been probed yet reports nothing. Defaults to a meter named like the runtime meter.
    /// </param>
    public StatusProbeTracker(IOptions<HealthCheckServiceOptions> health, StatusOptions options, TimeProvider clock, Meter? meter = null)
    {
        this.health = health;
        this.options = options;
        this.clock = clock;
        var target = meter ?? (_ownedMeter = new Meter("Lari.AI.Runtime"));
        target.CreateObservableGauge(
            "lari.dependency.up",
            () => Observe(static probe => probe.Status == HealthStatus.Unhealthy ? 0d : 1d),
            unit: "{state}",
            description: "1 while the last probe of the dependency answered, 0 when it failed (read from the background status probes)");
        target.CreateObservableGauge(
            "lari.dependency.probe.duration",
            () => Observe(static probe => probe.LatencyMs / 1000d),
            unit: "s",
            description: "Seconds the last probe of the dependency took");
    }

    private IEnumerable<Measurement<double>> Observe(Func<Probe, double> read)
    {
        List<Measurement<double>> measurements = [];
        lock (_gate)
        {
            foreach (var dependency in MetricDependencies)
            {
                if (_probes.TryGetValue(dependency, out var probe) && IsRegistered(dependency))
                {
                    measurements.Add(new Measurement<double>(read(probe), new KeyValuePair<string, object?>("dependency", dependency)));
                }
            }
        }

        return measurements;
    }

    private bool IsRegistered(string name) =>
        health.Value.Registrations.Any(registration => registration.Tags.Contains(Tag) && string.Equals(registration.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Disposes the meter this tracker created; a meter passed to the constructor is left to its owner.</summary>
    public void Dispose() => _ownedMeter?.Dispose();

    private static readonly Dictionary<string, string> DisplayNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mongodb"] = "MongoDB",
        ["postgresql"] = "PostgreSQL",
        ["redis"] = "Redis",
        ["qdrant"] = "Qdrant",
        ["neo4j"] = "Neo4j",
        ["storage"] = "Object storage",
        ["loki"] = "Loki",
        ["prometheus"] = "Prometheus",
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, Probe> _probes = new(StringComparer.OrdinalIgnoreCase);

    private sealed record Probe(HealthStatus Status, long LatencyMs, DateTimeOffset CheckedAt, DateTimeOffset? LastHealthyAt, string? Detail);

    /// <summary>Records one report of the publisher; only the entries of this report change.</summary>
    public void Record(HealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            foreach (var (name, entry) in report.Entries)
            {
                _probes.TryGetValue(name, out var previous);
                var healthy = entry.Status == HealthStatus.Healthy;
                _probes[name] = new Probe(
                    entry.Status,
                    (long)entry.Duration.TotalMilliseconds,
                    now,
                    healthy ? now : previous?.LastHealthyAt,
                    DetailOf(entry));
            }
        }
    }

    /// <summary>One row per registered status check, in registration order; a check that has not run yet is <c>unknown</c>.</summary>
    public IReadOnlyList<SystemStatusHealthItem> Snapshot()
    {
        var names = health.Value.Registrations
            .Where(registration => registration.Tags.Contains(Tag))
            .Select(registration => registration.Name)
            .ToList();
        lock (_gate)
        {
            return names.Select(name => _probes.TryGetValue(name, out var probe) ? ToItem(name, probe) : Unknown(name)).ToList();
        }
    }

    /// <summary>The label of a probe (for example <c>mongodb</c> becomes <c>MongoDB</c>); an unknown name is returned unchanged. Case-insensitive.</summary>
    /// <param name="name">The health-check name.</param>
    /// <returns>The display name.</returns>
    public static string DisplayNameOf(string name) => DisplayNames.TryGetValue(name, out var display) ? display : name;

    private SystemStatusHealthItem ToItem(string name, Probe probe)
    {
        var state = probe.Status switch
        {
            HealthStatus.Healthy => "healthy",
            HealthStatus.Degraded => "degraded",
            _ => "unhealthy"
        };
        var severity = probe.Status switch
        {
            HealthStatus.Unhealthy => StatusSeverity.Red,
            HealthStatus.Degraded => StatusSeverity.Amber,
            _ => probe.LatencyMs > options.Thresholds.LatencyAmberMs ? StatusSeverity.Amber : StatusSeverity.Ok
        };
        return new SystemStatusHealthItem(
            name, DisplayNameOf(name), state, severity.ToWire(), probe.LatencyMs, probe.LastHealthyAt, probe.CheckedAt, probe.Detail);
    }

    private static SystemStatusHealthItem Unknown(string name)
        => new(name, DisplayNameOf(name), "unknown", StatusSeverity.Unknown.ToWire(), null, null, null, null);

    /// <summary>
    /// A check reports its own description, which is written without a server name or credentials. A check that threw reports an
    /// exception message instead, which can name a host, so only a fixed text leaves.
    /// </summary>
    private static string? DetailOf(HealthReportEntry entry)
    {
        if (entry.Exception is not null)
        {
            return entry.Exception is OperationCanceledException or TimeoutException ? "Timed out" : "The check failed";
        }

        return string.IsNullOrWhiteSpace(entry.Description) ? null : entry.Description;
    }
}
