using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Xunit;

namespace Lari.AI.Data.Streaming.Tests;

public sealed class FeedPartitionSupervisorTests
{
    private static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(20);

    private static AgentRunEvent Event(long sequence)
        => new(AgentRunEventType.OutputDeltaProduced, "delta", DateTimeOffset.UtcNow) { RunId = AgentRunId.Create(), Sequence = sequence };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    [Fact]
    public async Task TwoSupervisorsOverOneFeed_RouteEachEventOnceInOrder()
    {
        var feed = new FakeFeed();
        var locks = new FakeLocks();
        var router = new RecordingRouter();
        var events = Enumerable.Range(1, 50).Select(i => Event(i)).ToList();
        foreach (var e in events) feed.Add(e);
        using var cts = new CancellationTokenSource();
        var a = new FeedPartitionSupervisor(feed, router, locks, 0, "a", null, TimeSpan.FromSeconds(30), Quick).RunAsync(cts.Token);
        var b = new FeedPartitionSupervisor(feed, router, locks, 0, "b", null, TimeSpan.FromSeconds(30), Quick).RunAsync(cts.Token);

        await WaitUntilAsync(() => router.Routed.Count >= events.Count);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        await cts.CancelAsync();
        await Task.WhenAll(a, b);

        Assert.Equal(events.Select(e => e.EventId), router.Routed.Select(e => e.EventId));
        Assert.Equal(events.Count, feed.AcknowledgedCount);
        Assert.Equal(1, locks.MaxConcurrentHolders);
    }

    [Fact]
    public async Task WhenTheHolderStops_AnotherSupervisorContinuesAfterTheLastAcknowledgedEvent()
    {
        var feed = new FakeFeed();
        var locks = new FakeLocks();
        var router = new RecordingRouter();
        var first = Enumerable.Range(1, 10).Select(i => Event(i)).ToList();
        foreach (var e in first) feed.Add(e);
        using var stopA = new CancellationTokenSource();
        using var all = new CancellationTokenSource();
        var a = new FeedPartitionSupervisor(feed, router, locks, 0, "a", null, TimeSpan.FromSeconds(30), Quick).RunAsync(stopA.Token);
        await WaitUntilAsync(() => router.Routed.Count >= first.Count);
        await stopA.CancelAsync();
        await a;

        var second = Enumerable.Range(11, 10).Select(i => Event(i)).ToList();
        foreach (var e in second) feed.Add(e);
        var b = new FeedPartitionSupervisor(feed, router, locks, 0, "b", null, TimeSpan.FromSeconds(30), Quick).RunAsync(all.Token);
        await WaitUntilAsync(() => router.Routed.Count >= first.Count + second.Count);
        await all.CancelAsync();
        await b;

        Assert.Equal(first.Concat(second).Select(e => e.EventId), router.Routed.Select(e => e.EventId));
    }

    [Fact]
    public async Task AFailedRouting_IsNotAcknowledgedAndLaterEventsAreStillRouted()
    {
        var feed = new FakeFeed();
        var router = new RecordingRouter();
        var events = Enumerable.Range(1, 3).Select(i => Event(i)).ToList();
        router.FailFor = events[1].EventId;
        foreach (var e in events) feed.Add(e);
        using var cts = new CancellationTokenSource();
        var run = new FeedPartitionSupervisor(feed, router, locks: null, 0, "a", null, TimeSpan.FromSeconds(30), Quick).RunAsync(cts.Token);

        await WaitUntilAsync(() => feed.AcknowledgedCount >= 2);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        var acknowledgedWhileFailing = feed.AcknowledgedIds.ToList();
        await cts.CancelAsync();
        await run;

        Assert.DoesNotContain(events[1].EventId, acknowledgedWhileFailing);
        Assert.Contains(events[0].EventId, acknowledgedWhileFailing);
        Assert.Contains(events[2].EventId, acknowledgedWhileFailing);
    }

    [Fact]
    public async Task AProcessLocalFeedIsReadWithoutTakingTheLease()
    {
        // The host with Redis injects the Redis lock service; a bus that only this process reads must keep working when Redis is down.
        var feed = new LocalBusFeed();
        var router = new RecordingRouter();
        var events = Enumerable.Range(1, 5).Select(i => Event(i)).ToList();
        foreach (var e in events) feed.Add(e);
        using var observer = new LariEventStreamingObserver(feed, router, null, new ThrowingLocks());

        observer.Start();
        await WaitUntilAsync(() => router.Routed.Count >= events.Count);
        await observer.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(events.Select(e => e.EventId), router.Routed.Select(e => e.EventId));
    }

    [Fact]
    public async Task ASharedFeedIsNotReadWhenTheLeaseCannotBeTaken()
    {
        var feed = new FakeFeed();
        feed.Add(Event(1));
        var router = new RecordingRouter();
        using var observer = new LariEventStreamingObserver(new SharedFeedBus(feed), router, null, new ThrowingLocks());

        observer.Start();
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await observer.StopAsync(TestContext.Current.CancellationToken);

        Assert.Empty(router.Routed);
    }

    private sealed class ThrowingLocks : IDistributedLockService
    {
        public Task<IDistributedLockHandle?> AcquireLockAsync(string resourceKey, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Redis is down.");
    }

    /// <summary>A process-local bus: it is its own one-partition feed and nobody else reads it.</summary>
    private sealed class LocalBusFeed : IRunEventBus, IRunEventFeed
    {
        private readonly FakeFeed _inner = new();

        public int PartitionCount => 1;

        public bool IsShared => false;

        public void Add(AgentRunEvent runEvent) => _inner.Add(runEvent);

        public IAsyncEnumerable<RunEventDelivery> ConsumePartitionAsync(int partition, string consumer, CancellationToken cancellationToken = default)
            => _inner.ConsumePartitionAsync(partition, consumer, cancellationToken);

        public ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public IAsyncEnumerable<AgentRunEvent> SubscribeAsync(AgentRunId runId, long? afterSequence = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default) => ValueTask.FromResult(0L);
    }

    /// <summary>A bus whose feed is shared with other processes (the Redis bus): reading needs the lease.</summary>
    private sealed class SharedFeedBus(FakeFeed feed) : IRunEventBus, IRunEventFeed
    {
        public int PartitionCount => 1;

        public IAsyncEnumerable<RunEventDelivery> ConsumePartitionAsync(int partition, string consumer, CancellationToken cancellationToken = default)
            => feed.ConsumePartitionAsync(partition, consumer, cancellationToken);

        public ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public IAsyncEnumerable<AgentRunEvent> SubscribeAsync(AgentRunId runId, long? afterSequence = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default) => ValueTask.FromResult(0L);
    }

    private sealed class BatchRecordingRouter : ILariEventRouter
    {
        private readonly object _gate = new();
        private readonly List<List<Guid>> _batches = [];

        public IReadOnlyList<List<Guid>> Batches
        {
            get { lock (_gate) { return [.. _batches]; } }
        }

        public ValueTask RouteEventAsync(AgentRunEvent @event, CancellationToken ct = default)
        {
            lock (_gate) { _batches.Add([@event.EventId]); }
            return ValueTask.CompletedTask;
        }

        public ValueTask RouteEventsAsync(IReadOnlyList<AgentRunEvent> events, CancellationToken ct = default)
        {
            lock (_gate) { _batches.Add([.. events.Select(e => e.EventId)]); }
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task EventsThatAreWaitingTogether_AreRoutedAsBatchesInOrderAndAcknowledgedOnce()
    {
        var feed = new FakeFeed();
        var router = new BatchRecordingRouter();
        var events = Enumerable.Range(1, 250).Select(i => Event(i)).ToList();
        foreach (var e in events) feed.Add(e);
        using var cts = new CancellationTokenSource();
        var run = new FeedPartitionSupervisor(feed, router, locks: null, 0, "a", null, TimeSpan.FromSeconds(30), Quick).RunAsync(cts.Token);

        await WaitUntilAsync(() => feed.AcknowledgedCount >= events.Count);
        await cts.CancelAsync();
        await run;

        var batches = router.Batches;
        Assert.Equal(events.Select(e => e.EventId), batches.SelectMany(b => b));
        Assert.All(batches, batch => Assert.True(batch.Count <= FeedPartitionSupervisor.MaxBatchSize));
        Assert.True(batches.Count < events.Count, $"{batches.Count} routing calls for {events.Count} events");
        Assert.Equal(events.Count, feed.AcknowledgedCount);
    }

    [Fact]
    public async Task ABatchThatFails_IsRoutedAgainOneByOneSoOnlyTheFailingEventStaysUnacknowledged()
    {
        var feed = new FakeFeed();
        var router = new RecordingRouter();
        var events = Enumerable.Range(1, 5).Select(i => Event(i)).ToList();
        router.FailFor = events[2].EventId;
        foreach (var e in events) feed.Add(e);
        using var cts = new CancellationTokenSource();
        var run = new FeedPartitionSupervisor(feed, router, locks: null, 0, "a", null, TimeSpan.FromSeconds(30), Quick).RunAsync(cts.Token);

        await WaitUntilAsync(() => feed.AcknowledgedCount >= 4);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        var acknowledged = feed.AcknowledgedIds.ToList();
        await cts.CancelAsync();
        await run;

        Assert.DoesNotContain(events[2].EventId, acknowledged);
        Assert.Equal(4, acknowledged.Distinct().Count());
    }

    private sealed class RecordingRouter : ILariEventRouter
    {
        private readonly object _gate = new();
        private readonly List<AgentRunEvent> _routed = [];

        public Guid? FailFor { get; set; }

        public IReadOnlyList<AgentRunEvent> Routed
        {
            get
            {
                lock (_gate)
                {
                    return [.. _routed];
                }
            }
        }

        public ValueTask RouteEventAsync(AgentRunEvent @event, CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (FailFor == @event.EventId)
                {
                    throw new InvalidOperationException("sink down");
                }

                _routed.Add(@event);
            }

            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A one-partition feed with consumer-group behaviour: a delivery stays pending until it is acknowledged, and a pending one is delivered again.</summary>
    private sealed class FakeFeed : IRunEventFeed
    {
        private readonly object _gate = new();
        private readonly List<AgentRunEvent> _events = [];
        private readonly HashSet<int> _acknowledged = [];
        private readonly Dictionary<int, long> _pending = [];
        private int _next;

        public int PartitionCount => 1;

        public int AcknowledgedCount
        {
            get { lock (_gate) { return _acknowledged.Count; } }
        }

        public IReadOnlyList<Guid> AcknowledgedIds
        {
            get { lock (_gate) { return _acknowledged.Select(i => _events[i].EventId).ToList(); } }
        }

        public void Add(AgentRunEvent runEvent)
        {
            lock (_gate)
            {
                _events.Add(runEvent);
            }
        }

        public async IAsyncEnumerable<RunEventDelivery> ConsumePartitionAsync(
            int partition, string consumer, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int? index = null;
                lock (_gate)
                {
                    // New entries first while any exist; a pending one (a failed or abandoned delivery) when there is nothing new.
                    if (_next < _events.Count)
                    {
                        index = _next++;
                        _pending[index.Value] = Environment.TickCount64;
                    }
                    else if (_pending.Where(p => Environment.TickCount64 - p.Value >= 50).Select(p => (int?)p.Key).Min() is { } idle)
                    {
                        // The claim idle time of the real feed: a delivery nobody acknowledged comes back after it.
                        index = idle;
                        _pending[idle] = Environment.TickCount64;
                    }
                }

                if (index is null)
                {
                    await Task.Delay(5, cancellationToken);
                    continue;
                }

                var taken = index.Value;
                yield return new RunEventDelivery(_events[taken], () =>
                {
                    lock (_gate)
                    {
                        _pending.Remove(taken);
                        _acknowledged.Add(taken);
                    }

                    return ValueTask.CompletedTask;
                });

                // A failed delivery is redelivered only after a pause (the claim idle time of the real feed).
            }
        }
    }

    private sealed class FakeLocks : IDistributedLockService
    {
        private readonly ConcurrentDictionary<string, string> _held = new();
        private int _holders;
        private int _maxHolders;

        public int MaxConcurrentHolders => _maxHolders;

        public Task<IDistributedLockHandle?> AcquireLockAsync(string resourceKey, TimeSpan? expiry = null, CancellationToken cancellationToken = default)
        {
            var token = Guid.NewGuid().ToString("N");
            if (!_held.TryAdd(resourceKey, token))
            {
                return Task.FromResult<IDistributedLockHandle?>(null);
            }

            var now = Interlocked.Increment(ref _holders);
            int seen;
            while ((seen = Volatile.Read(ref _maxHolders)) < now && Interlocked.CompareExchange(ref _maxHolders, now, seen) != seen)
            {
            }

            return Task.FromResult<IDistributedLockHandle?>(new Handle(this, resourceKey, token, expiry ?? TimeSpan.FromSeconds(30)));
        }

        private sealed class Handle(FakeLocks owner, string key, string token, TimeSpan expiry) : IDistributedLockHandle
        {
            private int _released;

            public string ResourceKey => key;

            public string OwnerToken => token;

            public TimeSpan Expiry => expiry;

            public Task<bool> RenewAsync(CancellationToken cancellationToken = default) => Task.FromResult(_released == 0);

            public Task ReleaseAsync(CancellationToken cancellationToken = default)
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    owner._held.TryRemove(key, out _);
                    Interlocked.Decrement(ref owner._holders);
                }

                return Task.CompletedTask;
            }

            public void Dispose() => ReleaseAsync().GetAwaiter().GetResult();

            public async ValueTask DisposeAsync() => await ReleaseAsync();
        }
    }
}
