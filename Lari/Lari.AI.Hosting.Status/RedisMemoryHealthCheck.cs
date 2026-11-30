using Lari.AI.Distribution.Redis.Monitoring;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Lari.AI.Hosting.Status;

/// <summary>
/// The <c>redis-memory</c> check: degraded at <c>Lari:Redis:Memory:WarnPercent</c> (80) and unhealthy at <c>CriticalPercent</c> (95) of
/// Redis memory, or when Redis did not answer the last reading. It reads what the memory probe last measured and calls Redis itself
/// never. Tagged <c>redis</c>, not <c>ready</c>: it shows in <c>/health</c> and does not make a pod unready.
/// </summary>
internal sealed class RedisMemoryHealthCheck(RedisMemoryProbe probe, IOptions<RedisMemoryHealthOptions> options) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!probe.HasPolled)
        {
            // Before the first reading "down" would only mean "not measured yet": a starting host must not report itself unhealthy.
            return Task.FromResult(HealthCheckResult.Healthy("Redis memory has not been read yet."));
        }

        var snapshot = probe.Snapshot;
        var (level, description) = RedisMemoryAssessment.Evaluate(snapshot, options.Value);
        var data = new Dictionary<string, object>
        {
            ["usedBytes"] = snapshot.UsedBytes,
            ["maxBytes"] = snapshot.MaxBytes,
            ["feedLag"] = snapshot.FeedLag,
            ["feedPending"] = snapshot.FeedPending,
        };
        var result = level switch
        {
            RedisMemoryLevel.Unhealthy => HealthCheckResult.Unhealthy(description, data: data),
            RedisMemoryLevel.Degraded => HealthCheckResult.Degraded(description, data: data),
            _ => HealthCheckResult.Healthy(description, data),
        };
        return Task.FromResult(result);
    }
}
