using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Lari.AI.Extensions.Web.Status;

/// <summary>
/// Receives the report of the health checks tagged <c>status</c> every probe period (the framework runs them on a timer, see
/// <c>HealthCheckPublisherOptions</c>) and hands it to the <see cref="StatusProbeTracker"/>.
/// </summary>
public sealed class StatusHealthPublisher(StatusProbeTracker tracker) : IHealthCheckPublisher
{
    /// <summary>Records the report in the tracker; completes synchronously.</summary>
    /// <param name="report">The report of the health checks tagged <c>status</c>.</param>
    /// <param name="cancellationToken">Not used.</param>
    /// <returns>A completed task.</returns>
    public Task PublishAsync(HealthReport report, CancellationToken cancellationToken)
    {
        tracker.Record(report);
        return Task.CompletedTask;
    }
}
