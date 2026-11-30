namespace Lari.AI.Distribution.Redis.Monitoring;

/// <summary>The thresholds of the <c>redis-memory</c> health check, bound from <c>Lari:Redis:Memory</c>.</summary>
public sealed class RedisMemoryHealthOptions
{
    /// <summary>The configuration section the options are bound from.</summary>
    public const string SectionName = "Lari:Redis:Memory";

    /// <summary>Used memory percentage from which the check is degraded.</summary>
    public int WarnPercent { get; set; } = 80;

    /// <summary>Used memory percentage from which the check is unhealthy.</summary>
    public int CriticalPercent { get; set; } = 95;
}

/// <summary>The level of a Redis memory reading.</summary>
public enum RedisMemoryLevel
{
    /// <summary>Used memory is below the warning percentage, or Redis has no memory limit.</summary>
    Healthy,
    /// <summary>Used memory has reached the warning percentage but not the critical one.</summary>
    Degraded,
    /// <summary>Redis did not answer, or used memory has reached the critical percentage.</summary>
    Unhealthy
}

/// <summary>Judges a <see cref="RedisMemorySnapshot"/> against the thresholds; the host's health check adapts the result.</summary>
public static class RedisMemoryAssessment
{
    /// <summary>
    /// Unhealthy when Redis did not answer or used memory reached the critical percentage, degraded from the warning percentage,
    /// healthy otherwise (also when Redis has no <c>maxmemory</c>, where a ratio does not exist).
    /// </summary>
    public static (RedisMemoryLevel Level, string Description) Evaluate(RedisMemorySnapshot snapshot, RedisMemoryHealthOptions options)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(options);
        if (!snapshot.Up)
        {
            return (RedisMemoryLevel.Unhealthy, "Redis did not answer the last memory reading.");
        }

        if (snapshot.MaxBytes <= 0)
        {
            return (RedisMemoryLevel.Healthy, "Redis has no maxmemory set; no ratio to judge.");
        }

        var percent = snapshot.UsedRatio * 100;
        var text = $"Redis uses {percent:0.#} percent of its memory limit.";
        if (percent >= options.CriticalPercent)
        {
            return (RedisMemoryLevel.Unhealthy, text);
        }

        return percent >= options.WarnPercent ? (RedisMemoryLevel.Degraded, text) : (RedisMemoryLevel.Healthy, text);
    }
}
