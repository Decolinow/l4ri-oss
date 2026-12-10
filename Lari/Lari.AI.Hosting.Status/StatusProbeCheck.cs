using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Lari.AI.Hosting.Status;

/// <summary>
/// Base of the probes of the System status screen. A probe has its own timeout and returns on time even when the client it calls
/// ignores the cancellation token. The result carries a fixed text and, on success, what the dependency reports about itself
/// (a version): never a server name, a user, a URL or an exception message, which can all name a host.
/// </summary>
internal abstract class StatusProbeCheck(string label, TimeSpan timeout) : IHealthCheck
{
    /// <summary>The timeout of one probe, also passed to the registration so the framework enforces it too.</summary>
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Calls the dependency once. Returns a short detail for a healthy answer (a version), or null.</summary>
    protected abstract Task<string?> ProbeAsync(CancellationToken cancellationToken);

    /// <summary>Turns a probe failure into a result; a check that knows more (an HTTP status) overrides it.</summary>
    protected virtual HealthCheckResult Failure(Exception exception)
        => exception is TimeoutException or OperationCanceledException
            ? HealthCheckResult.Unhealthy($"{label} did not answer in time")
            : HealthCheckResult.Unhealthy($"{label} is not reachable");

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout);
        try
        {
            var detail = await ProbeAsync(linked.Token).WaitAsync(timeout, cancellationToken);
            return HealthCheckResult.Healthy(string.IsNullOrWhiteSpace(detail) ? $"{label} is reachable" : detail);
        }
        catch (Exception exception)
        {
            // The registration timeout (the same length as the probe's own) cancels the token the framework passes in, so a
            // cancelled token does not mean the caller gave up: the timer of the framework can win the race against the probe's
            // own timer. Every failure, a timeout and a cancellation included, is a result with a fixed text; rethrowing it made
            // the framework log "threw an unhandled exception" for a dependency that was merely slow.
            return Failure(exception);
        }
    }
}
