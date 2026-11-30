using System.Diagnostics.Metrics;
using Lari.AI.Extensions.Web.Status;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Status;

/// <summary>The tracker publishes what the background probes measured as <c>lari.dependency.up</c> and <c>lari.dependency.probe.duration</c>.</summary>
public sealed class DependencyHealthMetricsTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    private static HealthCheckRegistration Registration(string name, params string[] tags)
        => new(name, _ => throw new NotSupportedException(), failureStatus: null, tags: tags);

    private static StatusProbeTracker Tracker(Meter meter)
        => new(
            Options.Create(new HealthCheckServiceOptions
            {
                Registrations =
                {
                    Registration("mongodb", "status"),
                    Registration("redis", "status"),
                    Registration("neo4j", "status"),
                    Registration("custom-check", "status"),
                    Registration("qdrant", "ready"),
                },
            }),
            new StatusOptions(),
            new FakeClock(Start),
            meter);

    private static HealthReport Report(params (string Name, HealthStatus Status, int Ms)[] entries)
        => new(
            entries.ToDictionary(
                entry => entry.Name,
                entry => new HealthReportEntry(entry.Status, entry.Status.ToString(), TimeSpan.FromMilliseconds(entry.Ms), null, null)),
            TimeSpan.FromMilliseconds(5));

    private static Dictionary<string, Dictionary<string, double>> Collect(Meter meter)
    {
        var seen = new Dictionary<string, Dictionary<string, double>>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter, meter)) l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            var dependency = tags.ToArray().Single(static tag => tag.Key == "dependency").Value!.ToString()!;
            if (!seen.TryGetValue(instrument.Name, out var byDependency)) seen[instrument.Name] = byDependency = [];
            byDependency[dependency] = value;
        });
        listener.Start();
        listener.RecordObservableInstruments();
        return seen;
    }

    [Fact]
    public void BeforeTheFirstReport_NothingIsReported()
    {
        using var meter = new Meter("dependency-test-" + Guid.NewGuid());
        using var tracker = Tracker(meter);

        Assert.Empty(Collect(meter));
    }

    [Fact]
    public void AHealthyProbeIsOneAndAFailedOneIsZero_WithTheDurationInSeconds()
    {
        using var meter = new Meter("dependency-test-" + Guid.NewGuid());
        using var tracker = Tracker(meter);
        tracker.Record(Report(("mongodb", HealthStatus.Healthy, 12), ("redis", HealthStatus.Unhealthy, 3000), ("neo4j", HealthStatus.Degraded, 800)));

        var seen = Collect(meter);

        Assert.Equal(1, seen["lari.dependency.up"]["mongodb"]);
        Assert.Equal(0, seen["lari.dependency.up"]["redis"]);
        Assert.Equal(1, seen["lari.dependency.up"]["neo4j"]);
        Assert.Equal(0.012, seen["lari.dependency.probe.duration"]["mongodb"], 6);
        Assert.Equal(3, seen["lari.dependency.probe.duration"]["redis"], 6);
    }

    [Fact]
    public void OnlyTheFixedDependencyNamesOfStatusChecksAreLabelled()
    {
        using var meter = new Meter("dependency-test-" + Guid.NewGuid());
        using var tracker = Tracker(meter);
        // custom-check is a status check with a name outside the vocabulary; qdrant is in it but is not a status check here.
        tracker.Record(Report(("mongodb", HealthStatus.Healthy, 1), ("custom-check", HealthStatus.Healthy, 1), ("qdrant", HealthStatus.Healthy, 1)));

        var seen = Collect(meter);

        Assert.Equal(["mongodb"], seen["lari.dependency.up"].Keys.ToArray());
        Assert.All(seen["lari.dependency.up"].Keys, dependency => Assert.Contains(dependency, StatusProbeTracker.MetricDependencies));
    }

    [Fact]
    public void ALaterReportReplacesTheValue()
    {
        using var meter = new Meter("dependency-test-" + Guid.NewGuid());
        using var tracker = Tracker(meter);
        tracker.Record(Report(("redis", HealthStatus.Unhealthy, 3000)));
        tracker.Record(Report(("redis", HealthStatus.Healthy, 4)));

        Assert.Equal(1, Collect(meter)["lari.dependency.up"]["redis"]);
    }
}
