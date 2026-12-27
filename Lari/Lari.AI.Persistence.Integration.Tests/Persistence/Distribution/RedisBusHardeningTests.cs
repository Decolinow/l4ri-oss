using Lari.AI.Core.Runs.Domain;
using Lari.AI.Data.Streaming;
using Lari.AI.Distribution.Redis.Locks;
using Lari.AI.Distribution.Redis.Runs;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Persistence.Integration.Tests;

/// <summary>
/// The bounds of the Redis bus against a real Redis: the run stream is capped and expires, a lock epoch has a TTL and never goes
/// back, readers are woken by a notification (and recover from a lost one), the partitioned feed keeps the events of a run in order
/// and is read by one holder per partition, and an unacknowledged entry comes back. Each test uses its own consumer group and
/// its own run ids, so other classes publishing to the shared feed keys do not disturb it.
/// </summary>
public sealed class RedisBusHardeningTests : IAsyncLifetime
{
    private IConnectionMultiplexer? _redis;

    public async ValueTask InitializeAsync() => _redis = await IntegrationInfrastructure.TryConnectRedisAsync();

    public async ValueTask DisposeAsync()
    {
        if (_redis is not null)
        {
            await _redis.DisposeAsync();
        }
    }

    private IConnectionMultiplexer Redis
    {
        get
        {
            if (_redis is null)
            {
                Assert.Skip("Redis is not reachable.");
            }

            return _redis!;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RedisRunEventBus NewBus(IConnectionMultiplexer redis, Action<RedisEventBusOptions>? configure = null)
    {
        var options = new RedisEventBusOptions { FeedGroup = "it-" + Guid.NewGuid().ToString("N")[..12] };
        configure?.Invoke(options);
        return new RedisRunEventBus(redis, Options.Create(options));
    }

    private static AgentRunEvent Event(AgentRunId runId, AgentRunEventType type, long sequence)
        => new(type, "payload", DateTimeOffset.UtcNow) { RunId = runId, Sequence = sequence };

    [Fact]
    public async Task StreamExpiresAfterTheTerminalEvent()
    {
        var bus = NewBus(Redis);
        var runId = AgentRunId.Create();

        await bus.PublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), Ct);
        var active = await Redis.GetDatabase().KeyTimeToLiveAsync($"lari:run:events:{runId}");
        await bus.PublishAsync(Event(runId, AgentRunEventType.RunCompleted, 2), Ct);
        var terminal = await Redis.GetDatabase().KeyTimeToLiveAsync($"lari:run:events:{runId}");

        Assert.InRange(active!.Value.TotalMinutes, 100, 120);
        Assert.InRange(terminal!.Value.TotalSeconds, 1, 60);
    }

    [Fact]
    public async Task StreamExpiresAfterActiveRetentionWithoutEvents()
    {
        var bus = NewBus(Redis, o => o.ActiveRetention = TimeSpan.FromMinutes(5));
        var runId = AgentRunId.Create();

        await bus.PublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), Ct);

        var ttl = await Redis.GetDatabase().KeyTimeToLiveAsync($"lari:run:events:{runId}");
        Assert.InRange(ttl!.Value.TotalSeconds, 1, 300);
    }

    [Fact]
    public async Task StreamIsCappedByRunStreamMaxLength()
    {
        var bus = NewBus(Redis, o => o.RunStreamMaxLength = 100);
        var runId = AgentRunId.Create();

        for (var i = 1; i <= 600; i++)
        {
            await bus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, i), Ct);
        }

        // The trim is approximate (whole nodes of about 100 entries): well below the 600 published, never above cap plus a node.
        var length = await Redis.GetDatabase().StreamLengthAsync($"lari:run:events:{runId}");
        Assert.InRange(length, 100, 300);
        Assert.Equal(600, await bus.GetLastSequenceAsync(runId, Ct));
    }

    [Fact]
    public async Task LongRun_ReconnectGetsTheRetainedTailInOrderAndNothingNewerIsLost()
    {
        var bus = NewBus(Redis, o => o.RunStreamMaxLength = 1_000);
        var runId = AgentRunId.Create();
        for (var i = 1; i <= 4_999; i++)
        {
            await bus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, i), Ct);
        }

        await bus.PublishAsync(Event(runId, AgentRunEventType.RunCompleted, 5_000), Ct);

        // A subscriber that is only slightly behind gets everything after its sequence.
        var recent = await ReadAllAsync(bus, runId, afterSequence: 4_900);
        Assert.Equal(Enumerable.Range(4_901, 100).Select(i => (long)i), recent.Select(e => e.Sequence));

        // A subscriber that is far behind is told first that the live stream no longer starts where it needs, then gets the retained
        // tail, in order and ending at the terminal event: the head of the run is no longer in the live stream, so it is the durable
        // event store that serves it.
        var everything = await ReadAllAsync(bus, runId, afterSequence: 0);
        var signal = Assert.Single(everything, e => e.Type == AgentRunEventType.HistoryReloadRequired);
        Assert.Same(everything[0], signal);
        var all = everything.Skip(1).ToList();
        Assert.True(all.Count >= 1_000 && all.Count < 5_000, $"retained {all.Count}");
        Assert.Equal(all.Select(e => e.Sequence).OrderBy(x => x), all.Select(e => e.Sequence));
        Assert.Equal(5_000, all[^1].Sequence);
        Assert.Equal(all.Count, all.Select(e => e.EventId).Distinct().Count());
        // The signal names the highest sequence that is no longer in the live stream: the one just before the oldest retained.
        Assert.Equal(all[0].Sequence - 1, signal.Sequence);

        // A subscriber that already has what was trimmed is not told anything.
        var covered = await ReadAllAsync(bus, runId, afterSequence: signal.Sequence);
        Assert.DoesNotContain(covered, e => e.Type == AgentRunEventType.HistoryReloadRequired);
        Assert.Equal(all.Select(e => e.Sequence), covered.Select(e => e.Sequence));
    }

    [Fact]
    public async Task ARunThatWasNeverTrimmed_SignalsNothingToAnySubscriber()
    {
        var bus = NewBus(Redis, o => o.RunStreamMaxLength = 1_000);
        var runId = AgentRunId.Create();
        for (var i = 1; i <= 300; i++)
        {
            await bus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, i), Ct);
        }

        await bus.PublishAsync(Event(runId, AgentRunEventType.RunCompleted, 301), Ct);

        var all = await ReadAllAsync(bus, runId, afterSequence: 0);
        Assert.Equal(301, all.Count);
        Assert.DoesNotContain(all, e => e.Type == AgentRunEventType.HistoryReloadRequired);
        Assert.False(await Redis.GetDatabase().KeyExistsAsync($"lari:run:dropped:{runId}"));
    }

    private static async Task<List<AgentRunEvent>> ReadAllAsync(RedisRunEventBus bus, AgentRunId runId, long afterSequence)
    {
        var events = new List<AgentRunEvent>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        await foreach (var runEvent in bus.SubscribeAsync(runId, afterSequence, cts.Token))
        {
            events.Add(runEvent);
        }

        return events;
    }

    [Fact]
    public async Task FeedKeepsUnacknowledgedEntriesUpToTheHardCap()
    {
        var bus = NewBus(Redis, o => { o.FeedPartitions = 1; o.AllRunsStreamMaxLength = 1_000; o.FeedHardMaxLength = 10_000; });
        var db = Redis.GetDatabase();
        var before = await db.StreamLengthAsync("lari:run:events:feed:0");
        var runId = AgentRunId.Create();

        for (var i = 1; i <= 1_500; i++)
        {
            await bus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, i), Ct);
        }

        // Nothing acknowledged anything: the publish script never trims below the hard cap.
        Assert.True(await db.StreamLengthAsync("lari:run:events:feed:0") >= Math.Min(before + 1_500, 10_000) - 200);
    }

    [Fact]
    public async Task NotifyWakesASubscriberWithoutPolling()
    {
        var bus = NewBus(Redis);
        var runId = AgentRunId.Create();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        var received = new TaskCompletionSource<AgentRunEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Task.Run(async () =>
        {
            await foreach (var evt in bus.SubscribeAsync(runId, cancellationToken: cts.Token))
            {
                received.TrySetResult(evt);
                return;
            }
        }, cts.Token);
        await Task.Delay(300, Ct);

        var started = DateTimeOffset.UtcNow;
        await bus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, 1), Ct);
        var evt = await received.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // Well inside the one second fallback poll: the notification woke the reader.
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromMilliseconds(900));
        Assert.Equal(1, evt.Sequence);
        await cts.CancelAsync();
        await Task.WhenAny(reader, Task.Delay(2000, Ct));
    }

    [Fact]
    public async Task LostNotificationIsRecoveredByTheFallbackPoll()
    {
        var bus = NewBus(Redis);
        var runId = AgentRunId.Create();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        var received = new TaskCompletionSource<AgentRunEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            await foreach (var evt in bus.SubscribeAsync(runId, cancellationToken: cts.Token))
            {
                received.TrySetResult(evt);
                return;
            }
        }, cts.Token);
        await Task.Delay(300, Ct);

        // Appended without the notification the publish script sends.
        await Redis.GetDatabase().StreamAddAsync(
            $"lari:run:events:{runId}",
            [new NameValueEntry("type", "OutputDeltaProduced"), new NameValueEntry("seq", 1),
             new NameValueEntry("json", System.Text.Json.JsonSerializer.Serialize(Event(runId, AgentRunEventType.OutputDeltaProduced, 1)))]);

        var evt = await received.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(1, evt.Sequence);
        await cts.CancelAsync();
    }

    [Fact]
    public async Task AllEventsOfARunGoToOnePartitionInOrder()
    {
        var bus = NewBus(Redis, o => o.FeedPartitions = 4);
        var runId = AgentRunId.Create();
        var partition = RedisRunEventBus.PartitionOf(runId, 4);
        for (var i = 1; i <= 20; i++)
        {
            await bus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, i), Ct);
        }

        var seen = new List<long>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        await foreach (var delivery in bus.ConsumePartitionAsync(partition, "consumer-a", cts.Token))
        {
            if (delivery.Event.RunId == runId)
            {
                seen.Add(delivery.Event.Sequence);
            }

            await delivery.AcknowledgeAsync();
            if (seen.Count == 20)
            {
                break;
            }
        }

        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), seen);
        for (var other = 0; other < 4; other++)
        {
            if (other == partition) continue;
            var entries = await Redis.GetDatabase().StreamRangeAsync($"lari:run:events:feed:{other}");
            Assert.DoesNotContain(entries, e => e.Values.Any(v => v.Name == "json" && v.Value.ToString().Contains(runId.ToString(), StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task UnacknowledgedEntryIsRedeliveredAfterTheClaimIdle()
    {
        var bus = NewBus(Redis, o => { o.FeedPartitions = 1; o.FeedClaimIdle = TimeSpan.FromSeconds(10); });
        var runId = AgentRunId.Create();
        await bus.PublishAsync(Event(runId, AgentRunEventType.RunStarted, 1), Ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        var firstDelivery = DateTimeOffset.MinValue;
        var deliveries = 0;
        await foreach (var delivery in bus.ConsumePartitionAsync(0, "consumer-a", cts.Token))
        {
            if (delivery.Event.RunId != runId)
            {
                await delivery.AcknowledgeAsync();
                continue;
            }

            deliveries++;
            if (deliveries == 1)
            {
                firstDelivery = DateTimeOffset.UtcNow;
                continue; // handled badly: not acknowledged
            }

            await delivery.AcknowledgeAsync();
            break;
        }

        Assert.Equal(2, deliveries);
        Assert.True(DateTimeOffset.UtcNow - firstDelivery >= TimeSpan.FromSeconds(9));
    }

    [Fact]
    public async Task TwoObserversOverOneFeedPersistEachEventOnce()
    {
        var redis = Redis;
        var bus = NewBus(redis, o => o.FeedPartitions = 2);
        var locks = new RedisDistributedLockService(redis);
        var router = new RecordingRouter();
        var runIds = Enumerable.Range(0, 6).Select(_ => AgentRunId.Create()).ToList();
        using var observerA = new LariEventStreamingObserver(bus, router, null, locks);
        using var observerB = new LariEventStreamingObserver(bus, router, null, locks);
        observerA.Start();
        observerB.Start();

        foreach (var runId in runIds)
        {
            for (var sequence = 1; sequence <= 10; sequence++)
            {
                await bus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, sequence), Ct);
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        while (runIds.Sum(id => router.SequencesOf(id).Count) < 60)
        {
            await Task.Delay(100, timeout.Token);
        }

        await Task.Delay(1_000, Ct);
        foreach (var runId in runIds)
        {
            Assert.Equal(Enumerable.Range(1, 10).Select(i => (long)i), router.SequencesOf(runId));
        }
    }

    [Fact]
    public async Task WhenTheHolderDiesAnotherReplicaContinuesAfterTheLastAcknowledgedEntry()
    {
        var redis = Redis;
        var bus = NewBus(redis, o => o.FeedPartitions = 1);
        var locks = new RedisDistributedLockService(redis);
        var runId = AgentRunId.Create();
        var routerA = new RecordingRouter();
        var routerB = new RecordingRouter();
        var observerA = new LariEventStreamingObserver(bus, routerA, null, locks);
        observerA.Start();
        for (var sequence = 1; sequence <= 5; sequence++)
        {
            await bus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, sequence), Ct);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        while (routerA.SequencesOf(runId).Count < 5)
        {
            await Task.Delay(100, timeout.Token);
        }

        // Replica A goes away (its lease is released on stop); replica B takes the partition over and sees only what follows.
        await observerA.StopAsync(Ct);
        observerA.Dispose();
        using var observerB = new LariEventStreamingObserver(bus, routerB, null, locks);
        observerB.Start();
        for (var sequence = 6; sequence <= 8; sequence++)
        {
            await bus.PublishAsync(Event(runId, AgentRunEventType.OutputDeltaProduced, sequence), Ct);
        }

        while (routerB.SequencesOf(runId).Count < 3)
        {
            await Task.Delay(100, timeout.Token);
        }

        Assert.Equal([6L, 7L, 8L], routerB.SequencesOf(runId));
    }

    [Fact]
    public async Task Epoch_AfterFlush_IsHigherThanBefore()
    {
        var locks = new RedisDistributedLockService(Redis);
        var resource = "epoch-" + Guid.NewGuid().ToString("N");

        long previous;
        await using (var first = await locks.AcquireLockAsync(resource, TimeSpan.FromSeconds(30), Ct))
        {
            Assert.NotNull(first);
            previous = first.FencingToken;
        }

        await using (var second = await locks.AcquireLockAsync(resource, TimeSpan.FromSeconds(30), Ct))
        {
            Assert.NotNull(second);
            Assert.True(second.FencingToken > previous);
            previous = second.FencingToken;
        }

        // A flush or a restart of Redis loses the counter: the next one is seeded from the Redis clock, above every earlier token.
        await Redis.GetDatabase().KeyDeleteAsync($"lari:lock:epoch:{resource}");
        await using var third = await locks.AcquireLockAsync(resource, TimeSpan.FromSeconds(30), Ct);

        Assert.NotNull(third);
        Assert.True(third.FencingToken > previous);
    }

    [Fact]
    public async Task EpochKeyHasATtl()
    {
        var locks = new RedisDistributedLockService(Redis, Options.Create(new RedisEventBusOptions { FenceRetention = TimeSpan.FromHours(2) }));
        var resource = "epoch-ttl-" + Guid.NewGuid().ToString("N");

        await using var handle = await locks.AcquireLockAsync(resource, TimeSpan.FromSeconds(30), Ct);

        var ttl = await Redis.GetDatabase().KeyTimeToLiveAsync($"lari:lock:epoch:{resource}");
        Assert.NotNull(handle);
        Assert.InRange(ttl!.Value.TotalMinutes, 100, 120);
    }

    private sealed class RecordingRouter : ILariEventRouter
    {
        private readonly object _gate = new();
        private readonly List<AgentRunEvent> _events = [];

        public IReadOnlyList<long> SequencesOf(AgentRunId runId)
        {
            lock (_gate)
            {
                return _events.Where(e => e.RunId == runId).Select(e => e.Sequence).ToList();
            }
        }

        public ValueTask RouteEventAsync(AgentRunEvent @event, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _events.Add(@event);
            }

            return ValueTask.CompletedTask;
        }
    }
}
