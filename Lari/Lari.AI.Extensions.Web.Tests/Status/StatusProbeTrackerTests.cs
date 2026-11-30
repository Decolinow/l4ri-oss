using Lari.AI.Extensions.Web.Status;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Extensions.Web.Tests.Status;

public sealed class StatusProbeTrackerTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);

    private static HealthCheckRegistration Registration(string name, params string[] tags)
        => new(name, _ => throw new NotSupportedException(), failureStatus: null, tags: tags);

    private static StatusProbeTracker Tracker(FakeClock clock, StatusOptions? options = null)
        => new(
            Options.Create(new HealthCheckServiceOptions
            {
                Registrations = { Registration("qdrant", "status"), Registration("mongodb", "ready", "status"), Registration("self", "ready") }
            }),
            options ?? new StatusOptions(),
            clock);

    private static HealthReport Report(params (string Name, HealthStatus Status, int Ms, Exception? Error)[] entries)
        => new(
            entries.ToDictionary(
                entry => entry.Name,
                entry => new HealthReportEntry(entry.Status, entry.Status.ToString(), TimeSpan.FromMilliseconds(entry.Ms), entry.Error, null)),
            TimeSpan.FromMilliseconds(5));

    [Fact]
    public void UnknownBeforeTheFirstReport_AndOnlyStatusChecksAreListed()
    {
        var items = Tracker(new FakeClock(Start)).Snapshot();

        Assert.Equal(["qdrant", "mongodb"], items.Select(item => item.Name));
        Assert.All(items, item =>
        {
            Assert.Equal("unknown", item.State);
            Assert.Equal("unknown", item.Severity);
            Assert.Null(item.LatencyMs);
            Assert.Null(item.LastHealthyAt);
        });
        Assert.Equal("Qdrant", items[0].DisplayName);
    }

    [Fact]
    public void LastHealthyAt_SurvivesAnUnhealthyReport()
    {
        var clock = new FakeClock(Start);
        var tracker = Tracker(clock);
        tracker.Record(Report(("qdrant", HealthStatus.Healthy, 12, null)));
        clock.Advance(TimeSpan.FromSeconds(15));
        tracker.Record(Report(("qdrant", HealthStatus.Unhealthy, 3000, new TimeoutException("qdrant.internal:6334 timed out"))));

        var item = tracker.Snapshot().Single(candidate => candidate.Name == "qdrant");

        Assert.Equal("unhealthy", item.State);
        Assert.Equal("red", item.Severity);
        Assert.Equal(Start, item.LastHealthyAt);
        Assert.Equal(Start.AddSeconds(15), item.LastCheckedAt);
        // The detail is a fixed text: an exception message can name a host.
        Assert.Equal("Timed out", item.Detail);
    }

    [Theory]
    [InlineData(100, "ok")]
    [InlineData(500, "ok")]
    [InlineData(501, "amber")]
    [InlineData(2500, "amber")]
    public void SeverityFollowsTheLatencyThreshold(int latencyMs, string expected)
    {
        var tracker = Tracker(new FakeClock(Start));
        tracker.Record(Report(("qdrant", HealthStatus.Healthy, latencyMs, null)));

        Assert.Equal(expected, tracker.Snapshot().Single(item => item.Name == "qdrant").Severity);
    }

    [Fact]
    public void ADegradedProbeIsAmberAndAHigherConfiguredThresholdIsHonoured()
    {
        var options = new StatusOptions { Thresholds = new(LatencyAmberMs: 1000) };
        var tracker = Tracker(new FakeClock(Start), options);
        tracker.Record(Report(("qdrant", HealthStatus.Healthy, 900, null), ("mongodb", HealthStatus.Degraded, 20, null)));

        var items = tracker.Snapshot().ToDictionary(item => item.Name);

        Assert.Equal("ok", items["qdrant"].Severity);
        Assert.Equal("degraded", items["mongodb"].State);
        Assert.Equal("amber", items["mongodb"].Severity);
        Assert.Equal(Start, items["qdrant"].LastHealthyAt);
        Assert.Null(items["mongodb"].LastHealthyAt);
    }
}
