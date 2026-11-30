using System.Diagnostics.Metrics;
using System.Globalization;
using Lari.AI.Distribution.Redis.Runs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Monitoring;

/// <summary>What the memory probe last read from Redis.</summary>
/// <param name="Up">False when the last call did not reach Redis (or no call was made yet).</param>
/// <param name="UsedBytes"><c>used_memory</c>.</param>
/// <param name="MaxBytes"><c>maxmemory</c>; 0 when Redis has no limit.</param>
/// <param name="UsedRatio">Used over max; 0 when there is no limit.</param>
/// <param name="FeedLag">Feed entries not yet delivered to the observer group, summed over the partitions.</param>
/// <param name="FeedPending">Feed entries delivered and not yet acknowledged, summed over the partitions.</param>
/// <param name="Stats">Figures of <c>INFO clients</c> and <c>INFO stats</c>; absent in a reading of memory alone.</param>
/// <param name="FeedStreamLengths"><c>XLEN</c> of each feed partition, in partition order.</param>
/// <param name="FeedStreamCap">The hard cap of one feed partition (<see cref="RedisEventBusOptions.FeedHardMaxLength"/>).</param>
public sealed record RedisMemorySnapshot(
    bool Up,
    long UsedBytes,
    long MaxBytes,
    double UsedRatio,
    long FeedLag,
    long FeedPending,
    RedisServerStats? Stats = null,
    IReadOnlyList<long>? FeedStreamLengths = null,
    long FeedStreamCap = 0)
{
    /// <summary>The state before the first reading.</summary>
    public static RedisMemorySnapshot Unknown { get; } = new(false, 0, 0, 0, 0, 0);

    /// <summary>
    /// Reads <c>used_memory</c> and <c>maxmemory</c> from the text of <c>INFO memory</c> and, when the text also holds the
    /// clients and stats sections, the operations rate, the keyspace hits and misses, the evictions and the client counts.
    /// </summary>
    public static RedisMemorySnapshot FromInfo(
        string info,
        long feedLag = 0,
        long feedPending = 0,
        IReadOnlyList<long>? feedStreamLengths = null,
        long feedStreamCap = 0)
    {
        ArgumentNullException.ThrowIfNull(info);
        long used = 0, max = 0;
        var fields = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var line in info.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = line.Trim();
            var colon = text.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || text[0] == '#') continue;
            // Fields such as instantaneous_ops_per_sec are integers; a non-integer value (a human readable size, a version) is not read.
            if (long.TryParse(text.AsSpan(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            {
                fields[text[..colon]] = value;
            }
        }

        fields.TryGetValue("used_memory", out used);
        fields.TryGetValue("maxmemory", out max);
        var stats = fields.ContainsKey("keyspace_hits") || fields.ContainsKey("connected_clients")
            ? new RedisServerStats(
                fields.GetValueOrDefault("instantaneous_ops_per_sec"),
                fields.GetValueOrDefault("keyspace_hits"),
                fields.GetValueOrDefault("keyspace_misses"),
                fields.GetValueOrDefault("evicted_keys"),
                fields.GetValueOrDefault("blocked_clients"),
                fields.GetValueOrDefault("connected_clients"))
            : null;
        return new RedisMemorySnapshot(true, used, max, max > 0 ? (double)used / max : 0, feedLag, feedPending, stats, feedStreamLengths, feedStreamCap);
    }
}

/// <summary>The Redis figures the dashboards read from <c>INFO clients</c> and <c>INFO stats</c>. The hits, misses and evictions are cumulative since the Redis start.</summary>
public sealed record RedisServerStats(
    long OpsPerSecond,
    long KeyspaceHits,
    long KeyspaceMisses,
    long EvictedKeys,
    long BlockedClients,
    long ConnectedClients);

/// <summary>
/// Reads <c>INFO memory</c> and the lag of the feed group every <see cref="RedisEventBusOptions.MemoryPollInterval"/> and exposes the
/// result as the <c>lari.redis.*</c> gauges, to the bus (<see cref="IRedisMemoryPressure"/>: above the high watermark it stops writing
/// delta events to the live tail) and to the health check. The API is the source of truth for the alerts, not an exporter: the
/// rules of the chart read these gauges. A failed call marks Redis as down and keeps no figure.
/// </summary>
public sealed class RedisMemoryProbe : BackgroundService, IRedisMemoryPressure
{
    private static RedisMemorySnapshot _latest = RedisMemorySnapshot.Unknown;

    private readonly Func<CancellationToken, Task<RedisMemorySnapshot>> _reader;
    private readonly RedisEventBusOptions _options;
    private readonly ILogger<RedisMemoryProbe>? _logger;
    private RedisMemorySnapshot _snapshot = RedisMemorySnapshot.Unknown;
    private int _polled;

    static RedisMemoryProbe()
    {
        var meter = RedisDiagnostics.Meter;
        meter.CreateObservableGauge("lari.redis.memory.used_bytes", () => Latest.UsedBytes, "By", "Redis used_memory.");
        meter.CreateObservableGauge("lari.redis.memory.max_bytes", () => Latest.MaxBytes, "By", "Redis maxmemory (0 when no limit is set).");
        meter.CreateObservableGauge("lari.redis.memory.used_ratio", () => Latest.UsedRatio, null, "Redis used memory over maxmemory (0 when no limit is set).");
        meter.CreateObservableGauge("lari.redis.up", () => Latest.Up ? 1 : 0, null, "1 when the last call to Redis answered, 0 when it did not.");
        meter.CreateObservableGauge("lari.redis.feed.lag", () => Latest.FeedLag, null, "Feed entries not yet delivered to the observer group.");
        meter.CreateObservableGauge("lari.redis.feed.pending", () => Latest.FeedPending, null, "Feed entries delivered and not yet acknowledged.");

        // The figures of INFO stats and INFO clients and the length of the bus streams against their cap. A reading without
        // them (Redis down, or an older probe text) reports nothing instead of zero.
        meter.CreateObservableGauge<long>("lari.redis.ops_per_second", () => Stat(static s => s.OpsPerSecond), "{op}", "Redis instantaneous_ops_per_sec.");
        meter.CreateObservableGauge<long>("lari.redis.blocked_clients", () => Stat(static s => s.BlockedClients), "{client}", "Redis blocked_clients (clients waiting on a blocking call).");
        meter.CreateObservableGauge<long>("lari.redis.connected_clients", () => Stat(static s => s.ConnectedClients), "{client}", "Redis connected_clients.");
        meter.CreateObservableCounter<long>("lari.redis.keyspace.hits", () => Stat(static s => s.KeyspaceHits), "{hit}", "Redis keyspace_hits since the Redis start.");
        meter.CreateObservableCounter<long>("lari.redis.keyspace.misses", () => Stat(static s => s.KeyspaceMisses), "{miss}", "Redis keyspace_misses since the Redis start.");
        meter.CreateObservableCounter<long>("lari.redis.evicted_keys", () => Stat(static s => s.EvictedKeys), "{key}", "Redis evicted_keys since the Redis start (an eviction can lose bus entries).");
        meter.CreateObservableGauge<long>("lari.redis.stream.length", StreamLengths, "{entry}", "Entries in each feed stream of the run event bus (the stream label is the partition).");
        meter.CreateObservableGauge<long>("lari.redis.stream.cap", StreamCaps, "{entry}", "Hard cap of each feed stream of the run event bus (the stream label is the partition).");
    }

    /// <summary>The label value of feed partition <paramref name="partition"/> on the stream gauges.</summary>
    internal static string StreamLabel(int partition) => $"feed-{partition}";

    private static IEnumerable<Measurement<long>> Stat(Func<RedisServerStats, long> read) =>
        Latest is { Up: true, Stats: { } stats } ? [new Measurement<long>(read(stats))] : [];

    private static IEnumerable<Measurement<long>> StreamLengths() =>
        Latest is { Up: true, FeedStreamLengths: { } lengths }
            ? lengths.Select(static (length, partition) => new Measurement<long>(length, new KeyValuePair<string, object?>("stream", StreamLabel(partition))))
            : [];

    private static IEnumerable<Measurement<long>> StreamCaps() =>
        Latest is { Up: true, FeedStreamLengths: { } lengths, FeedStreamCap: > 0 and var cap }
            ? lengths.Select(static (_, partition) => partition).Select(partition => new Measurement<long>(cap, new KeyValuePair<string, object?>("stream", StreamLabel(partition))))
            : [];

    /// <summary>
    /// The connection is resolved on each reading through <paramref name="redis"/>, not when the host starts: a Redis that is down at
    /// start must not stop the host (a failed connection is a reading of "down", like any failed call).
    /// </summary>
    public RedisMemoryProbe(
        Func<IConnectionMultiplexer> redis,
        IOptions<RedisEventBusOptions>? options = null,
        ILogger<RedisMemoryProbe>? logger = null)
        : this(
            cancellationToken => ReadAsync(redis(), options?.Value ?? new RedisEventBusOptions()),
            options?.Value ?? new RedisEventBusOptions(),
            logger)
    {
    }

    /// <summary>For tests: the reading is supplied by <paramref name="reader"/> instead of a connection.</summary>
    internal RedisMemoryProbe(
        Func<CancellationToken, Task<RedisMemorySnapshot>> reader,
        RedisEventBusOptions options,
        ILogger<RedisMemoryProbe>? logger = null)
    {
        _reader = reader;
        _options = options;
        _logger = logger;
    }

    /// <summary>The most recent reading of the probe of this process (the gauges report it).</summary>
    public static RedisMemorySnapshot Latest => Volatile.Read(ref _latest);

    /// <summary>The most recent reading of this probe.</summary>
    public RedisMemorySnapshot Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>True once the probe has made its first reading (successful or not): before it, "down" would only mean "not measured yet".</summary>
    public bool HasPolled => Volatile.Read(ref _polled) == 1;

    /// <inheritdoc />
    public bool IsAboveHighWatermark => Snapshot is { Up: true, MaxBytes: > 0 } snapshot
        && snapshot.UsedRatio * 100 >= _options.HighWatermarkPercent;

    /// <summary>
    /// Reads Redis once and publishes the result; any failure marks Redis as down. Nothing but a cancellation may leave here: an
    /// exception out of a background service stops the whole host.
    /// </summary>
    public async Task PollAsync(CancellationToken cancellationToken = default)
    {
        RedisMemorySnapshot snapshot;
        try
        {
            snapshot = await _reader(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning("Redis memory could not be read ({ErrorType}: {Message}); reporting Redis as down.", exception.GetType().Name, Clip(exception.Message));
            snapshot = RedisMemorySnapshot.Unknown;
        }

        Volatile.Write(ref _snapshot, snapshot);
        Volatile.Write(ref _latest, snapshot);
        Volatile.Write(ref _polled, 1);
    }

    // The text of a Redis exception names the command, never a value or the password; it is clipped to keep a log line short.
    private static string Clip(string message) => message.Length <= 200 ? message : message[..200];

    /// <summary>Reads the Redis memory figures once at start and then on every poll interval until the host stops. A failed reading is logged and published as an unknown (down) snapshot; the loop goes on.</summary>
    /// <param name="stoppingToken">Signals that the host is stopping.</param>
    /// <returns>A task that completes when the host stops.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.MemoryPollInterval);
        do
        {
            await PollAsync(stoppingToken).ConfigureAwait(false);
        }
        while (await WaitAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<RedisMemorySnapshot> ReadAsync(IConnectionMultiplexer redis, RedisEventBusOptions options)
    {
        var db = redis.GetDatabase();
        // INFO is an admin command for StackExchange.Redis (it refuses it unless the connection was opened with allowAdmin, which would
        // also unlock FLUSHALL and CONFIG for the whole API): a one-line script reads the same text without widening the connection.
        // The same call also reads the clients and stats sections (operations rate, hits, misses, evictions, client counts).
        var info = (string?)await db.ScriptEvaluateAsync("return redis.call('INFO', 'memory', 'clients', 'stats')").ConfigureAwait(false) ?? string.Empty;
        if (info.Length == 0)
        {
            throw new InvalidOperationException("Redis answered an empty INFO memory.");
        }

        long lag = 0, pending = 0;
        var lengths = new long[options.FeedPartitions];
        for (var partition = 0; partition < options.FeedPartitions; partition++)
        {
            try
            {
                lengths[partition] = await db.StreamLengthAsync(RedisRunEventBus.FeedKey(partition)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is RedisServerException or RedisCommandException)
            {
                // A missing stream has length 0 (XLEN answers 0); any other server refusal leaves the length unknown as 0.
            }

            StreamGroupInfo[] groups;
            try
            {
                groups = await db.StreamGroupInfoAsync(RedisRunEventBus.FeedKey(partition)).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is RedisServerException or RedisCommandException)
            {
                continue; // The partition has no stream yet (XINFO answers "no such key"), or the server does not offer the command.
            }

            foreach (var group in groups.Where(g => g.Name == options.FeedGroup))
            {
                lag += group.Lag ?? 0;
                pending += group.PendingMessageCount;
            }
        }

        return RedisMemorySnapshot.FromInfo(info, lag, pending, lengths, options.FeedHardMaxLength);
    }
}
