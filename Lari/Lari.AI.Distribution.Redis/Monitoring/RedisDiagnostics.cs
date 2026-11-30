using System.Diagnostics.Metrics;

namespace Lari.AI.Distribution.Redis.Monitoring;

/// <summary>
/// The meter of the Redis coordination project (name <see cref="MeterName"/>, subscribed to by the host's OpenTelemetry
/// pipeline). Counters live here; the observable gauges are created by the memory probe.
/// </summary>
public static class RedisDiagnostics
{
    /// <summary>The meter name the host's OpenTelemetry pipeline subscribes to.</summary>
    public const string MeterName = "Lari.AI.Distribution.Redis";

    internal static readonly Meter Meter = new(MeterName);

    /// <summary>Failed-login counter calls the Redis counter could not answer and the durable counter served instead.</summary>
    internal static readonly Counter<long> LoginAttemptsFallback = Meter.CreateCounter<long>(
        "lari.login_attempts.fallback",
        description: "Failed-login counter calls served by the durable store because Redis did not answer.");

    /// <summary>Delta events not written to a run's live tail because Redis memory is above the high watermark.</summary>
    internal static readonly Counter<long> BusShed = Meter.CreateCounter<long>(
        "lari.redis.bus.shed",
        description: "Delta events not written to the live tail of a run because Redis memory is above the high watermark.");

    /// <summary>Publishes Redis refused (out of memory) or could not answer; the run is not failed.</summary>
    internal static readonly Counter<long> BusWriteFailures = Meter.CreateCounter<long>(
        "lari.redis.bus.write_failures",
        description: "Run event publishes that Redis refused or could not answer.");

    /// <summary>Feed publishes that found a partition at its hard cap, so older entries went before every observer acknowledged them.</summary>
    internal static readonly Counter<long> FeedTrimmedUnacked = Meter.CreateCounter<long>(
        "lari.redis.feed.trimmed_unacked",
        description: "Global feed publishes that hit the hard cap and trimmed entries that may not have been acknowledged.");

    /// <summary>Requests the Redis rate limiter judged with its process-local limiter because Redis did not answer in time.</summary>
    internal static readonly Counter<long> RateLimitFallback = Meter.CreateCounter<long>(
        "lari.ratelimit.fallback",
        description: "Rate-limited requests judged by the process-local limiter because Redis did not answer within the limiter timeout (the limit is then per replica).");

    /// <summary>Times the access cache's invalidation subscriber could not connect or subscribe (it retries; the in-process cache is bypassed meanwhile).</summary>
    internal static readonly Counter<long> AccessCacheSubscribeFailures = Meter.CreateCounter<long>(
        "lari.access.cache.subscribe_failures",
        description: "Failures of the access cache invalidation subscriber to connect or subscribe; the in-process access cache is bypassed until it succeeds.");

    /// <summary>Lock operations that failed because Redis did not answer (locks fail closed).</summary>
    internal static readonly Counter<long> LockFailures = Meter.CreateCounter<long>(
        "lari.redis.lock.failures",
        description: "Distributed lock operations that failed because Redis did not answer.");
}
