using System.Diagnostics.Metrics;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Distribution.Redis.Identity;
using Lari.AI.Distribution.Redis.Monitoring;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Distribution.Redis.Tests.Identity;

public sealed class RedisFirstLoginAttemptStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RedisAnswers_TheDurableStoreIsNeverTouched()
    {
        var redis = new FakeStore();
        var durable = new FakeStore();
        var store = new RedisFirstLoginAttemptStore(redis, durable);

        await store.SetAsync("k", new LoginAttemptState(2, null), Ct);
        var loaded = await store.GetAsync("k", Ct);
        await store.ResetAsync("other", Ct);

        Assert.Equal(2, loaded!.FailureCount);
        Assert.Equal(0, durable.Calls);
    }

    [Fact]
    public async Task RedisDown_FallsBackToTheDurableStoreAndCountsTheFallback()
    {
        var durable = new FakeStore();
        var store = new RedisFirstLoginAttemptStore(new FakeStore { Failure = new FakeRedisException() }, durable);
        var fallbacks = 0L;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == RedisDiagnostics.MeterName && instrument.Name == "lari.login_attempts.fallback")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref fallbacks, value));
        listener.Start();

        await store.SetAsync("k", new LoginAttemptState(4, null), Ct);
        var loaded = await store.GetAsync("k", Ct);
        await store.ResetAsync("k", Ct);

        Assert.Equal(4, loaded!.FailureCount);
        Assert.Null(await durable.GetAsync("k", Ct));
        // The meter is process-wide and other tests in this class may count too: at least this test's three calls.
        Assert.True(Interlocked.Read(ref fallbacks) >= 3);
    }

    [Fact]
    public async Task RedisDown_CountsTheFailureInTheDurableStore()
    {
        var durable = new FakeStore();
        ILoginAttemptStore store = new RedisFirstLoginAttemptStore(new FakeStore { Failure = new TimeoutException() }, durable);

        var result = await store.IncrementAsync("k", 5, TimeSpan.FromMinutes(15), Ct);

        Assert.Equal(1, result.State.FailureCount);
        Assert.Equal(1, (await durable.GetAsync("k", Ct))!.FailureCount);
    }

    [Fact]
    public async Task RedisTimeout_FallsBackToo()
    {
        var durable = new FakeStore();
        var store = new RedisFirstLoginAttemptStore(new FakeStore { Failure = new TimeoutException() }, durable);

        await store.SetAsync("k", new LoginAttemptState(1, null), Ct);

        Assert.Equal(1, (await durable.GetAsync("k", Ct))!.FailureCount);
    }

    [Fact]
    public async Task ACallerCancellation_IsNotAFallback()
    {
        var durable = new FakeStore();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var store = new RedisFirstLoginAttemptStore(new FakeStore { Failure = new OperationCanceledException() }, durable);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await store.GetAsync("k", cancelled.Token));

        Assert.Equal(0, durable.Calls);
    }

    [Fact]
    public async Task AnUnrelatedFailure_IsNotSwallowed()
    {
        var store = new RedisFirstLoginAttemptStore(new FakeStore { Failure = new InvalidOperationException("bug") }, new FakeStore());

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.GetAsync("k", Ct));
    }

    private sealed class FakeRedisException() : RedisException("down");

    private sealed class FakeStore : ILoginAttemptStore
    {
        private readonly Dictionary<string, LoginAttemptState> _entries = [];

        public Exception? Failure { get; init; }

        public int Calls { get; private set; }

        public ValueTask<LoginAttemptState?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Failure is not null) throw Failure;
            return ValueTask.FromResult(_entries.GetValueOrDefault(key));
        }

        public ValueTask SetAsync(string key, LoginAttemptState state, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Failure is not null) throw Failure;
            _entries[key] = state;
            return ValueTask.CompletedTask;
        }

        public ValueTask ResetAsync(string key, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Failure is not null) throw Failure;
            _entries.Remove(key);
            return ValueTask.CompletedTask;
        }
    }
}
