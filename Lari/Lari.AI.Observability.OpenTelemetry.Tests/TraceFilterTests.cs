using Xunit;

namespace Lari.AI.Observability.OpenTelemetry.Tests;

public class TraceFilterTests
{
    [Theory]
    [InlineData("/health", false)]
    [InlineData("/health/ready", false)]
    [InlineData("/Health/Live", false)]
    [InlineData("/metrics", false)]
    [InlineData("/api/lari/runs", true)]
    [InlineData("/api/health-report", true)]
    [InlineData("/metrics/export", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    public void IsTraceablePath_SkipsProbesAndTheScrape(string? path, bool expected) =>
        Assert.Equal(expected, LariOpenTelemetryExtensions.IsTraceablePath(path));
}
