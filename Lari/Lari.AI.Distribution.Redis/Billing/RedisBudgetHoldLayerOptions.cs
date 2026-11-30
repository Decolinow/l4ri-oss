namespace Lari.AI.Distribution.Redis.Billing;

/// <summary>Settings of the Redis budget hold layer; the host fills them from <c>Lari:Billing:Holds:*</c> (already validated there).</summary>
public sealed class RedisBudgetHoldLayerOptions
{
    /// <summary>The deadline of one Redis call before the layer serves the call from the durable store. Default 250 ms.</summary>
    public TimeSpan StoreTimeout { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How often queued holds and releases are applied to the durable store. Default 1 second.</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How often the layer is reconciled with the durable store. Default 1 minute.</summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The most live holds one tenant keeps. Default 5,000.</summary>
    public int MaxPerTenant { get; set; } = 5_000;

    /// <summary>How long Redis is not tried after it failed (the circuit breaker). Default 5 seconds.</summary>
    public TimeSpan DegradedFor { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The most mirror entries kept for the durable store; when full the oldest is dropped and counted. Default 10,000.</summary>
    public int MirrorQueueCapacity { get; set; } = 10_000;

    /// <summary>How long a Redis key outlives its latest hold. Default 60 seconds.</summary>
    public TimeSpan KeyGrace { get; set; } = TimeSpan.FromSeconds(60);
}
