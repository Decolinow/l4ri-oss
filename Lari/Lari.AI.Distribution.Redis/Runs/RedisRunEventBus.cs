using System.Runtime.CompilerServices;
using System.Text.Json;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Distribution.Redis.Monitoring;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Lari.AI.Distribution.Redis.Runs;

/// <summary>
/// Redis Streams <see cref="IRunEventBus"/> and <see cref="IRunEventFeed"/>. Every publication is one Lua script (one round trip):
/// it applies run fencing (<see cref="RunFencing"/>) when a token is given, appends the event to the run's live-tail stream and to
/// one partition of the global feed, sets the expiry of the run stream and notifies waiting readers. The check and the appends
/// cannot interleave with another worker's, which is what makes a fencing refusal exact. The script touches three keys, so a Redis
/// Cluster deployment needs them in one slot; that is not arranged by this adapter (single instance and Sentinel are unaffected).
/// </summary>
/// <remarks>
/// <para>Memory is bounded by the <see cref="RedisEventBusOptions"/>: a run stream is capped and expires (shortly after its terminal
/// event, or after a quiet period when the run died), the fence key expires, and a feed partition is trimmed only past what every
/// observer acknowledged, with a hard cap so a stuck reader cannot fill Redis. Above the high watermark the live tail drops delta
/// events (the feed, and so the durable history, keeps them).</para>
/// <para>The feed is partitioned by a stable hash of the run id, so the events of one run stay in order inside one stream, and
/// each partition is read through a consumer group by one active reader at a time (the lease is the caller's, see
/// <see cref="IRunEventFeed"/>).</para>
/// </remarks>
public sealed class RedisRunEventBus : IRunEventBus, IRunEventFeed
{
    private const string FenceKeyPrefix = "lari:run:fence:";
    private const string RunStreamKeyPrefix = "lari:run:events:";
    private const string FeedKeyPrefix = "lari:run:events:feed:";
    private const string RunNotifyPrefix = "lari:run:notify:";
    private const string FeedNotifyPrefix = "lari:run:notify:feed:";
    private const string DropMarkerKeyPrefix = "lari:run:dropped:";
    private const int FeedBatchSize = 50;
    private const int TrimEveryAcknowledged = 200;
    private static readonly TimeSpan FallbackPoll = TimeSpan.FromSeconds(1);

    // KEYS[1] fence key, KEYS[2] run stream, KEYS[3] feed partition stream, KEYS[4] drop marker of the run (a hash).
    // ARGV: 1 token (0 = unfenced), 2 event type, 3 sequence, 4 event json, 5 run stream max length, 6 feed hard max length,
    // 7 fence retention in seconds, 8 run stream expiry in milliseconds, 9 write the run stream (1) or shed it (0), 10 run id,
    // 11 feed partition. Returns 0 when the token is lower than the stored one (nothing is written), 1 when the event was
    // appended, 2 when it was appended to a feed partition that was already at its hard cap (older entries were trimmed).
    // The drop marker tells live-tail readers that the stream no longer holds everything: field trimId is the stream id of the
    // oldest entry left after a trim and trimSeq the highest sequence that went with the trimmed entries; field shedSeq is the highest
    // sequence of an event that was not written to the stream at all. It expires with the run stream.
    internal const string PublishScript = """
        local token = tonumber(ARGV[1])
        if token > 0 then
            local stored = tonumber(redis.call('get', KEYS[1]) or '0')
            if token < stored then
                return 0
            end
            redis.call('set', KEYS[1], ARGV[1], 'EX', ARGV[7])
        end
        local atCap = 0
        if ARGV[12] == '1' then
            if redis.call('xlen', KEYS[3]) >= tonumber(ARGV[6]) then
                atCap = 1
            end
            redis.call('xadd', KEYS[3], 'MAXLEN', '~', ARGV[6], '*', 'type', ARGV[2], 'seq', ARGV[3], 'json', ARGV[4])
            redis.call('publish', 'lari:run:notify:feed:' .. ARGV[11], ARGV[3])
        end
        if ARGV[9] == '1' then
            local oldest = nil
            if redis.call('xlen', KEYS[2]) >= tonumber(ARGV[5]) then
                oldest = redis.call('xrange', KEYS[2], '-', '+', 'COUNT', 1)[1]
            end
            redis.call('xadd', KEYS[2], 'MAXLEN', '~', ARGV[5], '*', 'type', ARGV[2], 'seq', ARGV[3], 'json', ARGV[4])
            redis.call('pexpire', KEYS[2], ARGV[8])
            redis.call('publish', 'lari:run:notify:' .. ARGV[10], ARGV[3])
            if oldest then
                local head = redis.call('xrange', KEYS[2], '-', '+', 'COUNT', 1)[1]
                if head[1] ~= oldest[1] then
                    local headSeq = 0
                    for i = 1, #head[2], 2 do
                        if head[2][i] == 'seq' then
                            headSeq = tonumber(head[2][i + 1])
                        end
                    end
                    redis.call('hset', KEYS[4], 'trimId', head[1], 'trimSeq', math.max(headSeq - 1, 0))
                    redis.call('pexpire', KEYS[4], ARGV[8])
                end
            end
        else
            local shed = tonumber(redis.call('hget', KEYS[4], 'shedSeq') or '0')
            if tonumber(ARGV[3]) > shed then
                redis.call('hset', KEYS[4], 'shedSeq', ARGV[3])
            end
            redis.call('pexpire', KEYS[4], ARGV[8])
        end
        if atCap == 1 then
            return 2
        end
        return 1
        """;

    // KEYS[1] fence key; ARGV: 1 token, 2 fence retention in seconds. Returns 1 when recorded, 0 when the token is lower.
    internal const string FenceScript = """
        local token = tonumber(ARGV[1])
        local stored = tonumber(redis.call('get', KEYS[1]) or '0')
        if token < stored then
            return 0
        end
        redis.call('set', KEYS[1], ARGV[1], 'EX', ARGV[2])
        return 1
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly RedisEventBusOptions _options;
    private readonly IRedisMemoryPressure? _pressure;

    /// <summary>Creates the bus.</summary>
    /// <param name="redis">The Redis connection.</param>
    /// <param name="options">Stream lengths, retention, partitions and timeouts; the defaults when <see langword="null"/>. Validated here, so invalid values throw from the constructor.</param>
    /// <param name="pressure">When it reports memory above the high watermark, delta events are kept out of the live tail; no shedding when <see langword="null"/>.</param>
    public RedisRunEventBus(
        IConnectionMultiplexer redis,
        IOptions<RedisEventBusOptions>? options = null,
        IRedisMemoryPressure? pressure = null)
    {
        _redis = redis;
        _options = options?.Value ?? new RedisEventBusOptions();
        _options.Validate();
        _pressure = pressure;
    }

    /// <inheritdoc />
    public int PartitionCount => _options.FeedPartitions;

    /// <summary>The key of the live-tail stream of <paramref name="runId"/>.</summary>
    internal static string RunStreamKey(AgentRunId runId) => $"{RunStreamKeyPrefix}{runId}";

    /// <summary>The key of the hash that records what the live-tail stream of <paramref name="runId"/> lost (see <see cref="PublishScript"/>).</summary>
    internal static string DropMarkerKey(AgentRunId runId) => $"{DropMarkerKeyPrefix}{runId}";

    /// <summary>The key of feed partition <paramref name="partition"/>.</summary>
    internal static string FeedKey(int partition) => $"{FeedKeyPrefix}{partition}";

    /// <summary>The feed partition of a run: a stable hash (FNV-1a over the id bytes), so every replica agrees.</summary>
    public static int PartitionOf(AgentRunId runId, int partitions)
    {
        var hash = 2166136261u;
        Span<byte> bytes = stackalloc byte[16];
        runId.Value.TryWriteBytes(bytes);
        foreach (var value in bytes)
        {
            hash = (hash ^ value) * 16777619u;
        }

        return (int)(hash % (uint)partitions);
    }

    internal static bool IsTerminal(AgentRunEventType type)
        => type is AgentRunEventType.RunCompleted
            or AgentRunEventType.RunFailed
            or AgentRunEventType.RunCancelled
            or AgentRunEventType.BudgetExceeded
            or AgentRunEventType.ContextLimitExceeded;

    private static bool IsDelta(AgentRunEventType type)
        => type is AgentRunEventType.OutputDeltaProduced or AgentRunEventType.ReasoningDeltaProduced;

    /// <inheritdoc/>
    /// <remarks>Publishes without a fencing token (<see cref="RunFencing.Unfenced"/>); the result of the publish is not reported.</remarks>
    public async ValueTask PublishAsync(AgentRunEvent @event, CancellationToken cancellationToken)
        => await TryPublishAsync(@event, RunFencing.Unfenced, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<bool> TryPublishAsync(
        AgentRunEvent runEvent,
        long fencingToken,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var shed = IsDelta(runEvent.Type) && _pressure?.IsAboveHighWatermark == true;
        if (shed)
        {
            RedisDiagnostics.BusShed.Add(1);
        }

        var partition = PartitionOf(runEvent.RunId, _options.FeedPartitions);
        var runExpiry = IsTerminal(runEvent.Type) ? _options.TerminalRetention : _options.ActiveRetention;
        RedisResult result;
        try
        {
            result = await _redis.GetDatabase().ScriptEvaluateAsync(
                PublishScript,
                [
                    (RedisKey)$"{FenceKeyPrefix}{runEvent.RunId}",
                    (RedisKey)RunStreamKey(runEvent.RunId),
                    (RedisKey)FeedKey(partition),
                    (RedisKey)DropMarkerKey(runEvent.RunId)
                ],
                [
                    (RedisValue)fencingToken,
                    (RedisValue)runEvent.Type.ToString(),
                    (RedisValue)runEvent.Sequence,
                    (RedisValue)JsonSerializer.Serialize(runEvent),
                    (RedisValue)_options.RunStreamMaxLength,
                    (RedisValue)_options.FeedHardMaxLength,
                    (RedisValue)(long)_options.FenceRetention.TotalSeconds,
                    (RedisValue)(long)runExpiry.TotalMilliseconds,
                    (RedisValue)(shed ? 0 : 1),
                    (RedisValue)runEvent.RunId.ToString(),
                    (RedisValue)partition,
                    (RedisValue)(_options.FeedEnabled ? 1 : 0)
                ]).ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (exception.Message.Contains("OOM", StringComparison.Ordinal))
        {
            // Redis is out of memory: the event is lost to the bus (the run goes on, and the locks, which fail closed, are not
            // affected by this catch). The alert on memory is the guard.
            RedisDiagnostics.BusWriteFailures.Add(1);
            return true;
        }

        var code = (long)result;
        if (code == 2)
        {
            RedisDiagnostics.FeedTrimmedUnacked.Add(1);
        }

        return code != 0;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryFenceAsync(AgentRunId runId, long fencingToken, CancellationToken cancellationToken = default)
    {
        if (fencingToken == RunFencing.Unfenced)
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var result = await _redis.GetDatabase().ScriptEvaluateAsync(
            FenceScript,
            [(RedisKey)$"{FenceKeyPrefix}{runId}"],
            [(RedisValue)fencingToken, (RedisValue)(long)_options.FenceRetention.TotalSeconds]).ConfigureAwait(false);
        return (long)result == 1;
    }

    /// <inheritdoc/>
    /// <remarks>Reads the newest entry of the run's live-tail stream, so it returns 0 once that stream has expired or when the run has no events there; a caller that needs an older run reads the durable event store too.</remarks>
    public async ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default)
    {
        var db = _redis.GetDatabase();

        // The stream is append-only in insertion order, so the single most recent entry (by Redis stream ID, not our own "seq"
        // field) carries the highest sequence number ever published for this run. The stream expires some time after the run
        // ends: a caller that needs the number of an older run reads it from the durable event store as well.
        var entries = await db.StreamRangeAsync(RunStreamKey(runId), count: 1, messageOrder: Order.Descending).ConfigureAwait(false);
        if (entries.Length == 0)
        {
            return 0;
        }

        var seqValue = entries[0].Values.FirstOrDefault(v => v.Name == "seq").Value;
        return seqValue.IsNull ? 0 : (long)seqValue;
    }

    /// <inheritdoc/>
    /// <remarks>Reads the run's live-tail stream from its start, waking on a notify channel with a one second fallback poll. Ends after the first terminal event or when <paramref name="cancellationToken"/> is cancelled; events at or before <paramref name="afterSequence"/> and repeated event ids are skipped. A run id of <see cref="Guid.Empty"/> subscribes to the events of all runs.</remarks>
    public async IAsyncEnumerable<AgentRunEvent> SubscribeAsync(
        AgentRunId runId,
        long? afterSequence = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (runId.Value == Guid.Empty)
        {
            EnsureFeedEnabled();
            await foreach (var runEvent in SubscribeAllRunsAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return runEvent;
            }

            yield break;
        }

        var db = _redis.GetDatabase();
        var streamKey = RunStreamKey(runId);
        var lastId = "0-0";
        var minimumSequence = afterSequence ?? 0;
        var signalledThrough = minimumSequence;
        var seenEventIds = new HashSet<Guid>();

        // If this run already reached a terminal event at or before `afterSequence` (a caller resuming from exactly the run's
        // last-seen terminal sequence), the loop below would filter that event out every time and never observe the terminal
        // condition that ends it. Mirrors the equivalent fix in InMemoryRunEventBus.SubscribeAsync.
        var mostRecent = await db.StreamRangeAsync(streamKey, count: 1, messageOrder: Order.Descending).ConfigureAwait(false);
        if (mostRecent.Length > 0)
        {
            var typeValue = mostRecent[0].Values.FirstOrDefault(v => v.Name == "type").Value;
            var seqValue = mostRecent[0].Values.FirstOrDefault(v => v.Name == "seq").Value;
            if (!typeValue.IsNull && !seqValue.IsNull
                && Enum.TryParse<AgentRunEventType>(typeValue.ToString(), out var mostRecentType)
                && IsTerminal(mostRecentType)
                && (long)seqValue <= minimumSequence)
            {
                yield break;
            }
        }

        await using var waiter = await RedisRunNotifyWaiter.CreateAsync(_redis, $"{RunNotifyPrefix}{runId}").ConfigureAwait(false);
        while (!cancellationToken.IsCancellationRequested)
        {
            // Forget wake-ups from before this read: one that arrives after it is kept and ends the wait at once.
            waiter.Drain();
            var entries = await db.StreamReadAsync(streamKey, lastId, count: FeedBatchSize).ConfigureAwait(false);
            if (entries.Length == 0)
            {
                await waiter.WaitAsync(FallbackPoll, cancellationToken).ConfigureAwait(false);
                continue;
            }

            // What the live tail lost is told to the subscriber before it reads on, so that it reloads from the durable history
            // instead of working out a gap from the sequence numbers.
            var reloadThrough = await MissingThroughAsync(db, runId, lastId, signalledThrough).ConfigureAwait(false);
            if (reloadThrough > signalledThrough)
            {
                signalledThrough = reloadThrough;
                yield return new AgentRunEvent(
                    AgentRunEventType.HistoryReloadRequired,
                    "The live stream of the run lost events; reload them from the event store.",
                    DateTimeOffset.UtcNow)
                { RunId = runId, Sequence = reloadThrough };
            }

            foreach (var entry in entries)
            {
                lastId = entry.Id.ToString();
                if (IsAtOrBefore(entry, minimumSequence))
                {
                    // A reconnect reads the stream from its start: the entries the caller already has are skipped on the stored
                    // sequence, without parsing their JSON.
                    continue;
                }

                var @event = Deserialize(entry);
                if (@event is not null && @event.Sequence > minimumSequence && seenEventIds.Add(@event.EventId))
                {
                    yield return @event;
                    if (IsTerminal(@event.Type))
                    {
                        yield break;
                    }
                }
            }
        }
    }

    // The highest sequence that may be missing from what a reader of the run stream, positioned after stream id `readUpTo`, still
    // has to see, or 0 when nothing is missing. A trim loses the entries before the oldest one left (when the reader has not
    // passed them); a shed event is never written, so any shed sequence above what was already signalled counts.
    private async Task<long> MissingThroughAsync(IDatabase db, AgentRunId runId, string readUpTo, long signalledThrough)
    {
        var marker = await db.HashGetAllAsync(DropMarkerKey(runId)).ConfigureAwait(false);
        if (marker.Length == 0)
        {
            return 0;
        }

        var through = 0L;
        string? trimId = null;
        var trimSeq = 0L;
        foreach (var field in marker)
        {
            switch (field.Name.ToString())
            {
                case "trimId":
                    trimId = field.Value.ToString();
                    break;
                case "trimSeq":
                    trimSeq = (long)field.Value;
                    break;
                case "shedSeq":
                    through = Math.Max(through, (long)field.Value);
                    break;
            }
        }

        if (trimId is not null && trimSeq > signalledThrough && StreamIdIsBefore(readUpTo, trimId))
        {
            through = Math.Max(through, trimSeq);
        }

        return through > signalledThrough ? through : 0;
    }

    // Stream ids are "milliseconds-counter"; "0-0" is the position before the first entry.
    private static bool StreamIdIsBefore(string left, string right)
    {
        static (long Milliseconds, long Counter) Parse(string id)
        {
            var dash = id.IndexOf('-', StringComparison.Ordinal);
            return dash < 0
                ? (long.Parse(id, System.Globalization.CultureInfo.InvariantCulture), 0)
                : (long.Parse(id.AsSpan(0, dash), System.Globalization.CultureInfo.InvariantCulture),
                    long.Parse(id.AsSpan(dash + 1), System.Globalization.CultureInfo.InvariantCulture));
        }

        return Parse(left).CompareTo(Parse(right)) < 0;
    }

    // The all-runs view of a bus: every partition of the feed read from its start, without a group. A consumer that must not miss
    // or repeat events (the durable history, the sinks) uses IRunEventFeed instead.
    private async IAsyncEnumerable<AgentRunEvent> SubscribeAllRunsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var db = _redis.GetDatabase();
        var lastIds = Enumerable.Repeat("0-0", PartitionCount).ToArray();
        var seen = new HashSet<Guid>();
        while (!cancellationToken.IsCancellationRequested)
        {
            var any = false;
            for (var partition = 0; partition < PartitionCount; partition++)
            {
                var entries = await db.StreamReadAsync(FeedKey(partition), lastIds[partition], count: FeedBatchSize).ConfigureAwait(false);
                foreach (var entry in entries)
                {
                    any = true;
                    lastIds[partition] = entry.Id.ToString();
                    if (Deserialize(entry) is { } @event && seen.Add(@event.EventId))
                    {
                        yield return @event;
                    }
                }
            }

            if (!any)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<RunEventDelivery> ConsumePartitionAsync(
        int partition,
        string consumer,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(partition);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(partition, PartitionCount);
        ArgumentException.ThrowIfNullOrWhiteSpace(consumer);
        EnsureFeedEnabled();

        var db = _redis.GetDatabase();
        var key = (RedisKey)FeedKey(partition);
        var group = _options.FeedGroup;
        await EnsureGroupAsync(db, key, group).ConfigureAwait(false);

        await using var waiter = await RedisRunNotifyWaiter.CreateAsync(_redis, $"{FeedNotifyPrefix}{partition}").ConfigureAwait(false);
        // The deliveries may be acknowledged from another thread than the one reading the feed (a consumer that routes in batches).
        var acknowledgedGate = new object();
        RedisValue lastAcknowledged = RedisValue.Null;
        var acknowledgedSinceTrim = 0;
        var claimCursor = (RedisValue)"0-0";

        // The last acknowledged id when at least `minimum` entries (and one at least) were acknowledged since the last trim, which restarts the count.
        RedisValue? TakeAcknowledged(int minimum)
        {
            lock (acknowledgedGate)
            {
                if (acknowledgedSinceTrim == 0 || acknowledgedSinceTrim < minimum)
                {
                    return null;
                }

                acknowledgedSinceTrim = 0;
                return lastAcknowledged;
            }
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            waiter.Drain();

            // Entries a previous reader delivered and never acknowledged come first (it died, or its handler failed): they are
            // older than anything the group has not delivered yet, so order is kept as far as a retry can keep it.
            var claim = await db.StreamAutoClaimAsync(
                key, group, consumer, (long)_options.FeedClaimIdle.TotalMilliseconds, claimCursor, FeedBatchSize).ConfigureAwait(false);
            claimCursor = claim.NextStartId;
            var batch = claim.ClaimedEntries;
            if (batch.Length == 0)
            {
                claimCursor = "0-0";
                batch = await db.StreamReadGroupAsync(key, group, consumer, ">", count: FeedBatchSize).ConfigureAwait(false);
            }

            if (batch.Length == 0)
            {
                if (TakeAcknowledged(0) is { } idle)
                {
                    await TrimAcknowledgedAsync(db, key, group, idle).ConfigureAwait(false);
                }

                await waiter.WaitAsync(FallbackPoll, cancellationToken).ConfigureAwait(false);
                continue;
            }

            foreach (var entry in batch)
            {
                var entryId = entry.Id;
                var @event = Deserialize(entry);
                if (@event is null)
                {
                    // Nothing a reader can do with it: acknowledge so it does not come back.
                    await db.StreamAcknowledgeAsync(key, group, entryId).ConfigureAwait(false);
                    continue;
                }

                yield return new RunEventDelivery(@event, async () =>
                {
                    await db.StreamAcknowledgeAsync(key, group, entryId).ConfigureAwait(false);
                    lock (acknowledgedGate)
                    {
                        lastAcknowledged = entryId;
                        acknowledgedSinceTrim++;
                    }
                });

                if (TakeAcknowledged(TrimEveryAcknowledged) is { } trimAfter)
                {
                    await TrimAcknowledgedAsync(db, key, group, trimAfter).ConfigureAwait(false);
                }
            }
        }
    }

    // Removes acknowledged entries once the partition is longer than the soft cap: everything older than the first entry that is
    // still pending (or, with nothing pending, than the last one acknowledged). Entries not yet acknowledged are never removed here;
    // the hard cap of the publish script is the only thing that can drop them.
    internal async Task TrimAcknowledgedAsync(IDatabase db, RedisKey key, string group, RedisValue lastAcknowledged)
    {
        if (lastAcknowledged.IsNull || await db.StreamLengthAsync(key).ConfigureAwait(false) <= _options.AllRunsStreamMaxLength)
        {
            return;
        }

        var pending = await db.StreamPendingAsync(key, group).ConfigureAwait(false);
        var boundary = pending.PendingMessageCount > 0 && !pending.LowestPendingMessageId.IsNull
            ? pending.LowestPendingMessageId
            : lastAcknowledged;
        await db.StreamTrimByMinIdAsync(key, boundary, useApproximateMaxLength: true).ConfigureAwait(false);
    }

    /// <inheritdoc />
    bool IRunEventFeed.IsAvailable => _options.FeedEnabled;

    private void EnsureFeedEnabled()
    {
        if (!_options.FeedEnabled)
        {
            throw new InvalidOperationException(
                $"The run event feed is turned off ({RedisEventBusOptions.SectionName}:{nameof(RedisEventBusOptions.FeedEnabled)} is false), so it cannot be read.");
        }
    }

    private static async Task EnsureGroupAsync(IDatabase db, RedisKey key, string group)
    {
        try
        {
            await db.StreamCreateConsumerGroupAsync(key, group, "0-0", createStream: true).ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (exception.Message.StartsWith("BUSYGROUP", StringComparison.Ordinal))
        {
            // Another replica created it first.
        }
    }

    /// <summary>True when the entry carries a sequence number at or before <paramref name="sequence"/>; false when it has none.</summary>
    private static bool IsAtOrBefore(StreamEntry entry, long sequence)
    {
        if (sequence <= 0)
        {
            return false;
        }

        var value = entry.Values.FirstOrDefault(v => v.Name == "seq").Value;
        return !value.IsNull && value.TryParse(out long stored) && stored <= sequence;
    }

    private static AgentRunEvent? Deserialize(StreamEntry entry)
    {
        var jsonValue = entry.Values.FirstOrDefault(v => v.Name == "json").Value;
        if (jsonValue.IsNull)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<AgentRunEvent>(jsonValue.ToString());
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
