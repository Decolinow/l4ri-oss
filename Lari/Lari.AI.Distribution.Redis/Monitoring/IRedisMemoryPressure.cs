namespace Lari.AI.Distribution.Redis.Monitoring;

/// <summary>
/// What the bus asks about Redis memory before it writes a delta event to a run's live tail. The memory probe implements it from
/// <c>INFO memory</c>; a bus without a probe never sheds.
/// </summary>
public interface IRedisMemoryPressure
{
    /// <summary>True when the last reading was at or above the high watermark.</summary>
    bool IsAboveHighWatermark { get; }
}
