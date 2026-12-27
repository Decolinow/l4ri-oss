using System.Text.RegularExpressions;

namespace Lari.AI.Distribution.Redis.Runs;

/// <summary>
/// Bounds of the Redis run event bus and of the lock epoch counters, bound from <c>Lari:Redis:EventBus</c>. Every number exists so
/// that the memory the bus can take is a function of these values (see the sizing rule in the persistence documentation):
/// streams are capped, expire, and the counters carry a TTL. <see cref="Validate"/> lists every problem at once.
/// </summary>
public sealed partial class RedisEventBusOptions
{
    /// <summary>The configuration section the options are bound from.</summary>
    public const string SectionName = "Lari:Redis:EventBus";

    /// <summary>Approximate <c>MAXLEN</c> of a run's live-tail stream (history comes from the durable event store). 100 to 50,000.</summary>
    public int RunStreamMaxLength { get; set; } = 2_000;

    /// <summary>
    /// Whether every event is also written to the feed that the event streaming observer and the all-runs subscription read. Default true.
    /// Turn it off only where nothing reads the feed, and with the same value in every process that shares the Redis instance: it saves the
    /// second copy of each event, which otherwise stays until <see cref="FeedHardMaxLength"/>.
    /// </summary>
    public bool FeedEnabled { get; set; } = true;

    /// <summary>Entries one feed partition keeps while they are acknowledged by the observer group. 1,000 to 1,000,000.</summary>
    public int AllRunsStreamMaxLength { get; set; } = 20_000;

    /// <summary>Hard cap of a feed partition: beyond it entries go even when not acknowledged. At least 10 times <see cref="AllRunsStreamMaxLength"/>.</summary>
    public int FeedHardMaxLength { get; set; } = 200_000;

    /// <summary>Number of feed streams; a stable hash of the run id picks one, so a run's events stay in order. 1 to 64.</summary>
    public int FeedPartitions { get; set; } = 4;

    /// <summary>A run stream expires this long after its terminal event. 10 seconds to 7 days.</summary>
    public TimeSpan TerminalRetention { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>A run stream expires this long after its last event (renewed by every publish). 5 minutes to 24 hours.</summary>
    public TimeSpan ActiveRetention { get; set; } = TimeSpan.FromHours(2);

    /// <summary>TTL of the fence key and of the lock epoch key. 1 hour to 30 days.</summary>
    public TimeSpan FenceRetention { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Above this percentage of Redis memory the bus stops writing delta events to the live tail. 50 to 99.</summary>
    public int HighWatermarkPercent { get; set; } = 85;

    /// <summary>How often <c>INFO memory</c> is read for the watermark and the metrics. 5 seconds to 5 minutes.</summary>
    public TimeSpan MemoryPollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Consumer group of the global feed: letters, digits and <c>-</c>.</summary>
    public string FeedGroup { get; set; } = "lari-observers";

    /// <summary>Idle time after which another consumer takes a pending feed entry. 10 seconds to 1 hour.</summary>
    public TimeSpan FeedClaimIdle { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Throws one <see cref="InvalidOperationException"/> that lists every invalid value.</summary>
    public void Validate()
    {
        var problems = Problems();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                $"{SectionName} is not valid: {string.Join("; ", problems)}.");
        }
    }

    /// <summary>The problems <see cref="Validate"/> would report; empty when the options are valid.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        Range(nameof(RunStreamMaxLength), RunStreamMaxLength, 100, 50_000);
        Range(nameof(AllRunsStreamMaxLength), AllRunsStreamMaxLength, 1_000, 1_000_000);
        if (FeedHardMaxLength < AllRunsStreamMaxLength * 10L)
        {
            problems.Add($"{nameof(FeedHardMaxLength)} must be at least 10 times {nameof(AllRunsStreamMaxLength)} ({AllRunsStreamMaxLength * 10L})");
        }

        Range(nameof(FeedPartitions), FeedPartitions, 1, 64);
        Range(nameof(TerminalRetention), TerminalRetention, TimeSpan.FromSeconds(10), TimeSpan.FromDays(7));
        Range(nameof(ActiveRetention), ActiveRetention, TimeSpan.FromMinutes(5), TimeSpan.FromHours(24));
        Range(nameof(FenceRetention), FenceRetention, TimeSpan.FromHours(1), TimeSpan.FromDays(30));
        Range(nameof(HighWatermarkPercent), HighWatermarkPercent, 50, 99);
        Range(nameof(MemoryPollInterval), MemoryPollInterval, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5));
        Range(nameof(FeedClaimIdle), FeedClaimIdle, TimeSpan.FromSeconds(10), TimeSpan.FromHours(1));
        if (string.IsNullOrEmpty(FeedGroup) || !GroupName().IsMatch(FeedGroup))
        {
            problems.Add($"{nameof(FeedGroup)} must be letters, digits and '-' only");
        }

        return problems;

        void Range<T>(string name, T value, T min, T max) where T : IComparable<T>
        {
            if (value.CompareTo(min) < 0 || value.CompareTo(max) > 0)
            {
                problems.Add($"{name} must be between {min} and {max} (was {value})");
            }
        }
    }

    [GeneratedRegex("^[A-Za-z0-9-]+$")]
    private static partial Regex GroupName();
}
