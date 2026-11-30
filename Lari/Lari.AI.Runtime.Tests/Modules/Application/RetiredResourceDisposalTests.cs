using Lari.AI.Runtime.Modules.Application;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lari.AI.Runtime.Tests.Modules.Application;

/// <summary>
/// The tenant module caches dispose the resources they replace, remove or evict: once, never under an in-flight user,
/// without ever throwing into a caller, and all of them at host shutdown.
/// </summary>
public sealed class RetiredResourceDisposalTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    private static IReadOnlyDictionary<string, string> Config(string value)
        => new Dictionary<string, string> { ["Endpoint"] = value };

    private static TenantModuleResolutionCache<string, Probe> Cache(ManualClock clock, ILogger? logger = null)
        => new(Ttl, clock, Grace, logger);

    [Fact]
    public async Task AReplacedHandle_IsDisposedOnce_AfterTheGracePeriod()
    {
        var clock = new ManualClock();
        var cache = Cache(clock);
        var first = cache.Store("t", Config("a"), () => new Probe());
        var second = cache.Store("t", Config("b"), () => new Probe());

        cache.Sweep();
        await cache.SettleAsync();
        Assert.Equal(0, first.Disposals);

        clock.Advance(Grace + TimeSpan.FromSeconds(1));
        cache.Sweep();
        cache.Sweep();
        await cache.SettleAsync();

        Assert.Equal(1, first.Disposals);
        Assert.Equal(0, second.Disposals);
        Assert.Equal(0, cache.RetiredCount);
        await cache.DisposeAsync();
        Assert.Equal(1, first.Disposals);
        Assert.Equal(1, second.Disposals);
    }

    [Fact]
    public async Task AnUnchangedConfiguration_KeepsTheHandleAndDisposesNothing()
    {
        var clock = new ManualClock();
        var cache = Cache(clock);
        var first = cache.Store("t", Config("a"), () => new Probe());
        clock.Advance(Ttl + Grace + Grace);
        var again = cache.Store("t", Config("a"), () => new Probe());
        cache.Sweep();
        await cache.SettleAsync();

        Assert.Same(first, again);
        Assert.Equal(0, first.Disposals);
        await cache.DisposeAsync();
    }

    [Fact]
    public async Task ARemovedHandle_IsDisposedAfterTheGracePeriod()
    {
        var clock = new ManualClock();
        var cache = Cache(clock);
        var handle = cache.Store("t", Config("a"), () => new Probe());

        cache.Remove("t");
        clock.Advance(Grace);
        cache.Sweep();
        await cache.SettleAsync();

        Assert.Equal(1, handle.Disposals);
        Assert.False(cache.TryGetFresh("t", out _));
    }

    [Fact]
    public async Task AnInFlightUse_DelaysTheDisposalUntilItIsReleased()
    {
        var clock = new ManualClock();
        var cache = Cache(clock);
        var inFlight = cache.StoreAndAcquire("t", Config("a"), () => new Probe(), out var lease);

        cache.Store("t", Config("b"), () => new Probe());
        clock.Advance(Grace * 10);
        cache.Sweep();
        await cache.SettleAsync();
        Assert.Equal(0, inFlight.Disposals);
        Assert.Equal(1, cache.RetiredCount);

        lease.Dispose();
        lease.Dispose(); // releasing twice must not release another user's hold
        await cache.SettleAsync();

        Assert.Equal(1, inFlight.Disposals);
        Assert.Equal(0, cache.RetiredCount);
        await cache.DisposeAsync();
    }

    [Fact]
    public async Task AFreshLookupWithALease_HoldsTheHandleThroughAReplacement()
    {
        var clock = new ManualClock();
        var cache = Cache(clock);
        cache.Store("t", Config("a"), () => new Probe());
        Assert.True(cache.TryAcquireFresh("t", out var held, out var lease));

        cache.Store("t", Config("b"), () => new Probe());
        clock.Advance(Grace);
        cache.Sweep();
        await cache.SettleAsync();
        Assert.Equal(0, held.Disposals);

        lease.Dispose();
        await cache.SettleAsync();
        Assert.Equal(1, held.Disposals);
        await cache.DisposeAsync();
    }

    [Fact]
    public async Task Shutdown_DisposesEveryHandle_ServedRetiredAndLeased_AwaitingAsyncDisposal()
    {
        var clock = new ManualClock();
        var cache = Cache(clock);
        var retired = cache.Store("t1", Config("a"), () => new Probe());
        cache.Store("t1", Config("b"), () => new Probe());
        var served = cache.Store("t2", Config("a"), () => new Probe { AsyncDelay = TimeSpan.FromMilliseconds(50) });
        var leased = cache.StoreAndAcquire("t3", Config("a"), () => new Probe(), out _);

        await cache.DisposeAsync();

        Assert.Equal(1, retired.Disposals);
        Assert.Equal(1, served.Disposals);
        Assert.Equal(1, leased.Disposals);
        await cache.DisposeAsync(); // idempotent
        Assert.Equal(1, served.Disposals);
        Assert.Throws<ObjectDisposedException>(() => cache.Store("t4", Config("a"), () => new Probe()));
    }

    [Fact]
    public async Task ADisposalFailure_IsSwallowedAndLogged_AndTheOtherHandlesAreStillDisposed()
    {
        var clock = new ManualClock();
        var logger = new RecordingLogger();
        var cache = Cache(clock, logger);
        var failing = cache.Store("t", Config("a"), () => new Probe { Throws = true });
        var other = cache.Store("u", Config("a"), () => new Probe());

        cache.Store("t", Config("b"), () => new Probe());
        clock.Advance(Grace);
        cache.Sweep();
        await cache.SettleAsync();
        Assert.Equal(1, failing.Disposals);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning && entry.Exception is InvalidOperationException);

        cache.Remove("u");
        var shutdown = cache.DisposeAsync();
        await shutdown; // must not throw either
        Assert.Equal(1, other.Disposals);
    }

    [Fact]
    public async Task AThrowingSynchronousDisposal_DoesNotReachTheCallerThatReplacedIt()
    {
        var clock = new ManualClock();
        var cache = Cache(clock, new RecordingLogger());
        cache.Store("t", Config("a"), () => new Probe { Throws = true, Synchronous = true });

        var replacement = Record.Exception(() => cache.Store("t", Config("b"), () => new Probe()));
        clock.Advance(Grace);
        var sweep = Record.Exception(cache.Sweep);
        await cache.SettleAsync();

        Assert.Null(replacement);
        Assert.Null(sweep);
        await cache.DisposeAsync();
    }

    [Fact]
    public async Task ConcurrentResolveAndReplace_NeverDisposesALeasedHandle_AndDisposesEveryHandleExactlyOnce()
    {
        var clock = new ManualClock();
        var cache = Cache(clock);
        var created = new System.Collections.Concurrent.ConcurrentBag<Probe>();
        var violations = 0;
        Probe Create()
        {
            var probe = new Probe();
            created.Add(probe);
            return probe;
        }

        var workers = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 400; i++)
            {
                var key = "t" + (i % 3);
                var probe = cache.StoreAndAcquire(key, Config("v" + ((i + worker) % 5)), Create, out var lease);
                if (probe.Disposals != 0)
                {
                    Interlocked.Increment(ref violations);
                }

                if (i % 50 == 0)
                {
                    clock.Advance(Grace);
                    cache.Sweep();
                }

                if (probe.Disposals != 0)
                {
                    Interlocked.Increment(ref violations);
                }

                lease.Dispose();
                if (i % 7 == 0)
                {
                    cache.Remove(key);
                }
            }
        })).ToArray();
        await Task.WhenAll(workers);
        await cache.DisposeAsync();

        Assert.Equal(0, violations);
        Assert.NotEmpty(created);
        Assert.All(created, probe => Assert.Equal(1, probe.Disposals));
    }

    [Fact]
    public async Task TheClientCache_DisposesAReplacedClientOnce_AndEverythingAtShutdown()
    {
        var clock = new ManualClock();
        var cache = new TenantModuleClientCache<Probe>(Grace, clock);
        var first = cache.GetOrCreate("t", "m", Config("a"), () => new Probe());
        var second = cache.GetOrCreate("t", "m", Config("b"), () => new Probe());

        clock.Advance(Grace);
        cache.Sweep();
        await cache.SettleAsync();
        Assert.Equal(1, first.Disposals);
        Assert.Equal(0, second.Disposals);

        await cache.DisposeAsync();
        Assert.Equal(1, first.Disposals);
        Assert.Equal(1, second.Disposals);
    }

    private sealed class Probe : IAsyncDisposable, IDisposable
    {
        private int _disposals;

        public int Disposals => Volatile.Read(ref _disposals);

        public bool Throws { get; init; }

        public bool Synchronous { get; init; }

        public TimeSpan AsyncDelay { get; init; }

        public async ValueTask DisposeAsync()
        {
            if (AsyncDelay > TimeSpan.Zero)
            {
                await Task.Delay(AsyncDelay);
            }

            Count();
        }

        public void Dispose() => Count();

        private void Count()
        {
            Interlocked.Increment(ref _disposals);
            if (Throws)
            {
                throw new InvalidOperationException("The disposal failed.");
            }
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, Exception? Exception)> _entries = [];

        public IReadOnlyList<(LogLevel Level, Exception? Exception)> Entries
        {
            get { lock (_gate) return [.. _entries]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _entries.Add((logLevel, exception));
            }
        }
    }
}

