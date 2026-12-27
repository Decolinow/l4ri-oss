using System.Diagnostics.Metrics;
using System.Threading.RateLimiting;
using Lari.AI.Distribution.Redis.Monitoring;
using Lari.AI.Distribution.Redis.RateLimiting;
using StackExchange.Redis;
using Xunit;

namespace Lari.AI.Distribution.Redis.Tests.RateLimiting;

/// <summary>
/// The Redis sliding-window limiter against a fake Redis call: what the lease says when Redis answers, and what happens when Redis is
/// down, slow or erroring (the process-local limiter of the partition judges the request and <c>lari.ratelimit.fallback</c> is counted).
/// No Redis is needed.
/// </summary>
public sealed class RateLimiterFallbackTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private sealed class FallbackCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly string _policy;
        private long _count;

        public FallbackCounter(string policy)
        {
            _policy = policy;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == RedisDiagnostics.MeterName && instrument.Name == "lari.ratelimit.fallback")
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key == "policy" && Equals(tag.Value, _policy))
                    {
                        Interlocked.Add(ref _count, measurement);
                    }
                }
            });
            _listener.Start();
        }

        public long Count => Interlocked.Read(ref _count);

        public void Dispose() => _listener.Dispose();
    }

    private static string UniquePolicy() => "test-" + Guid.NewGuid().ToString("N")[..10];

    private static RedisSlidingWindowRateLimiter Limiter(
        Func<int, CancellationToken, Task<RedisRateLimitDecision>> call,
        string policy,
        int permitLimit = 3,
        TimeSpan? timeout = null,
        TimeSpan? cooldown = null,
        RedisRateLimiterCircuit? circuit = null)
        => new(call, policy, permitLimit, Window, segmentsPerWindow: 4, timeout, cooldown, circuit: circuit);

    private static Task<RedisRateLimitDecision> Accept() => Task.FromResult(new RedisRateLimitDecision(true, TimeSpan.Zero));

    [Fact]
    public async Task RedisAdmits_TheLeaseIsAcquired_AndNothingFallsBack()
    {
        var policy = UniquePolicy();
        using var counter = new FallbackCounter(policy);
        using var limiter = Limiter((_, _) => Accept(), policy);

        using var lease = await limiter.AcquireAsync(1, TestContext.Current.CancellationToken);

        Assert.True(lease.IsAcquired);
        Assert.Equal(0, counter.Count);
    }

    [Fact]
    public async Task RedisRefuses_TheLeaseCarriesRetryAfter()
    {
        using var limiter = Limiter(
            (_, _) => Task.FromResult(new RedisRateLimitDecision(false, TimeSpan.FromSeconds(7))), UniquePolicy());

        using var lease = await limiter.AcquireAsync(1, TestContext.Current.CancellationToken);

        Assert.False(lease.IsAcquired);
        Assert.True(lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter));
        Assert.Equal(TimeSpan.FromSeconds(7), retryAfter);
    }

    [Fact]
    public async Task RedisDown_TheLocalLimiterAnswers_AndEachFallbackIsCounted()
    {
        var policy = UniquePolicy();
        using var counter = new FallbackCounter(policy);
        using var limiter = Limiter((_, _) => throw new RedisException("Redis is down."), policy, permitLimit: 2);
        var ct = TestContext.Current.CancellationToken;

        using var first = await limiter.AcquireAsync(1, ct);
        using var second = await limiter.AcquireAsync(1, ct);
        using var third = await limiter.AcquireAsync(1, ct);

        // One persistent local limiter per partition: the third request is over the limit of 2, not a fresh window.
        Assert.True(first.IsAcquired);
        Assert.True(second.IsAcquired);
        Assert.False(third.IsAcquired);
        Assert.Equal(3, counter.Count);
    }

    [Fact]
    public async Task RedisSlowerThanTheTimeout_TheLocalLimiterAnswers()
    {
        var policy = UniquePolicy();
        using var counter = new FallbackCounter(policy);
        using var limiter = Limiter(
            async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return new RedisRateLimitDecision(true, TimeSpan.Zero);
            },
            policy,
            timeout: TimeSpan.FromMilliseconds(30));

        using var lease = await limiter.AcquireAsync(1, TestContext.Current.CancellationToken);

        Assert.True(lease.IsAcquired);
        Assert.Equal(1, counter.Count);
    }

    [Fact]
    public async Task AfterAFailure_RedisIsLeftAloneForTheCooldown_ThenAskedAgain()
    {
        var calls = 0;
        using var limiter = Limiter(
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                throw new RedisException("Redis answered with an error.");
            },
            UniquePolicy(),
            permitLimit: 100,
            cooldown: TimeSpan.FromMilliseconds(200),
            circuit: new RedisRateLimiterCircuit(failuresBeforeOpen: 1));
        var ct = TestContext.Current.CancellationToken;

        for (var i = 0; i < 5; i++)
        {
            using var lease = await limiter.AcquireAsync(1, ct);
            Assert.True(lease.IsAcquired);
        }

        Assert.Equal(1, calls);

        await Task.Delay(TimeSpan.FromMilliseconds(300), ct);
        using var afterCooldown = await limiter.AcquireAsync(1, ct);

        Assert.True(afterCooldown.IsAcquired);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task TheCircuitOpensOnlyAfterFailuresInARow_AndASuccessStartsTheCountAgain()
    {
        var calls = 0;
        var fail = true;
        var circuit = new RedisRateLimiterCircuit(failuresBeforeOpen: 3);
        using var limiter = Limiter(
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return fail ? throw new RedisException("slow") : Accept();
            },
            UniquePolicy(),
            permitLimit: 100,
            cooldown: TimeSpan.FromSeconds(30),
            circuit: circuit);
        var ct = TestContext.Current.CancellationToken;

        // Two failures, then an answer: the count starts again, so two more failures still do not open it.
        using (await limiter.AcquireAsync(1, ct)) { }
        using (await limiter.AcquireAsync(1, ct)) { }
        fail = false;
        using (await limiter.AcquireAsync(1, ct)) { }
        fail = true;
        using (await limiter.AcquireAsync(1, ct)) { }
        using (await limiter.AcquireAsync(1, ct)) { }
        Assert.False(circuit.IsOpen);
        Assert.Equal(5, calls);

        // The third failure in a row opens it, and Redis is then left alone.
        using (await limiter.AcquireAsync(1, ct)) { }
        Assert.True(circuit.IsOpen);
        using (await limiter.AcquireAsync(1, ct)) { }
        Assert.Equal(6, calls);
    }

    [Fact]
    public void OpeningTheCircuit_LogsOneWarningWhileItStaysOpen()
    {
        var logger = new CapturingLogger();
        var circuit = new RedisRateLimiterCircuit(failuresBeforeOpen: 2, logger: logger);
        var cooldown = TimeSpan.FromSeconds(5);

        Assert.False(circuit.RecordFailure(cooldown, TimeSpan.FromMilliseconds(50), new TimeoutException()));
        Assert.Empty(logger.Warnings);
        Assert.True(circuit.RecordFailure(cooldown, TimeSpan.FromMilliseconds(50), new TimeoutException()));
        Assert.False(circuit.RecordFailure(cooldown, TimeSpan.FromMilliseconds(50), new TimeoutException()));
        Assert.True(circuit.RecordFailure(cooldown, TimeSpan.FromMilliseconds(50), new TimeoutException()));

        // Already open: a further opening does not write a second warning.
        Assert.Single(logger.Warnings);
        Assert.Contains("per replica", logger.Warnings[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Statistics_CountTheLeasesRedisAnswered()
    {
        var accept = true;
        using var limiter = Limiter(
            (_, _) => Task.FromResult(new RedisRateLimitDecision(accept, TimeSpan.FromSeconds(1))), UniquePolicy(), permitLimit: 10);
        var ct = TestContext.Current.CancellationToken;

        using (await limiter.AcquireAsync(1, ct)) { }
        using (await limiter.AcquireAsync(1, ct)) { }
        accept = false;
        using (await limiter.AcquireAsync(1, ct)) { }

        var statistics = limiter.GetStatistics();
        Assert.NotNull(statistics);
        Assert.Equal(2, statistics.TotalSuccessfulLeases);
        Assert.Equal(1, statistics.TotalFailedLeases);
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task LimitersThatShareACircuit_LeaveRedisAloneTogetherAfterOneFailure()
    {
        var circuit = new RedisRateLimiterCircuit(failuresBeforeOpen: 1);
        var callsA = 0;
        var callsB = 0;
        using var limiterA = new RedisSlidingWindowRateLimiter(
            (_, _) => { Interlocked.Increment(ref callsA); throw new RedisException("down"); },
            UniquePolicy(), 10, Window, 4, circuit: circuit);
        using var limiterB = new RedisSlidingWindowRateLimiter(
            (_, _) => { Interlocked.Increment(ref callsB); return Accept(); },
            UniquePolicy(), 10, Window, 4, circuit: circuit);
        var ct = TestContext.Current.CancellationToken;

        using var first = await limiterA.AcquireAsync(1, ct);
        using var second = await limiterB.AcquireAsync(1, ct);

        // B was never asked: A's failure opened the circuit they share, and B's local limiter answered.
        Assert.True(second.IsAcquired);
        Assert.Equal(1, callsA);
        Assert.Equal(0, callsB);
    }

    [Fact]
    public async Task ADatabaseThatCannotBeResolved_IsTheSameCaseAsRedisBeingDown()
    {
        var policy = UniquePolicy();
        using var counter = new FallbackCounter(policy);
        using var limiter = new RedisSlidingWindowRateLimiter(
            (Func<ValueTask<IDatabase>>)(() => throw new RedisException("The connection could not be created.")),
            policy, "partition", 5, Window, 4);

        using var lease = await limiter.AcquireAsync(1, TestContext.Current.CancellationToken);

        Assert.True(lease.IsAcquired);
        Assert.Equal(1, counter.Count);
    }

    [Fact]
    public async Task WhileTheLocalLimiterHoldsPermitsFromAnOutage_TheLimiterIsNotIdle()
    {
        using var limiter = Limiter((_, _) => throw new RedisException("down"), UniquePolicy(), permitLimit: 5);
        using var lease = await limiter.AcquireAsync(1, TestContext.Current.CancellationToken);
        Assert.True(lease.IsAcquired);

        // Dropping the limiter now would give the partition a fresh local window.
        Assert.Null(limiter.IdleDuration);
    }

    [Fact]
    public async Task TheSynchronousPath_NeitherCallsRedisNorAdmitsNorCounts_SoTheAsynchronousAskCountsOnce()
    {
        var calls = 0;
        var policy = UniquePolicy();
        using var counter = new FallbackCounter(policy);
        using var limiter = Limiter(
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Accept();
            },
            policy,
            permitLimit: 1);

        // What the ASP.NET Core middleware does: a synchronous attempt first (answered "not now"), then the asynchronous ask.
        using var first = limiter.AttemptAcquire(1);
        using var second = limiter.AttemptAcquire(1);
        Assert.False(first.IsAcquired);
        Assert.False(second.IsAcquired);
        Assert.Empty(first.MetadataNames);
        Assert.Equal(0, calls);

        using var asked = await limiter.AcquireAsync(1, TestContext.Current.CancellationToken);

        Assert.True(asked.IsAcquired);
        Assert.Equal(1, calls);
        Assert.Equal(0, counter.Count);
    }

    [Fact]
    public async Task ACancelledCaller_IsNotAFallback()
    {
        var policy = UniquePolicy();
        using var counter = new FallbackCounter(policy);
        using var limiter = Limiter(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return new RedisRateLimitDecision(true, TimeSpan.Zero);
        }, policy);
        using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await limiter.AcquireAsync(1, cancelled.Token));

        Assert.Equal(0, counter.Count);
    }

    [Fact]
    public async Task IdleDuration_GrowsWhileUnusedAndRestartsOnUse()
    {
        using var limiter = Limiter((_, _) => Accept(), UniquePolicy());
        var ct = TestContext.Current.CancellationToken;
        await Task.Delay(120, ct);
        var idle = limiter.IdleDuration;

        Assert.NotNull(idle);
        Assert.True(idle >= TimeSpan.FromMilliseconds(100));

        using var lease = await limiter.AcquireAsync(1, ct);

        Assert.True(limiter.IdleDuration < idle);
    }

    [Fact]
    public async Task ADisposedLimiter_RefusesUse()
    {
        var limiter = Limiter((_, _) => Accept(), UniquePolicy());
        limiter.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await limiter.AcquireAsync(1, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void TheKeyIsThePolicyAndThePartition()
        => Assert.Equal("lari:rl:lari-runs:tenant-1:user-1", RedisSlidingWindowRateLimiter.KeyOf("lari-runs", "tenant-1:user-1"));
}
