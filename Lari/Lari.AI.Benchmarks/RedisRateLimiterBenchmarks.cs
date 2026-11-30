using System.Threading.RateLimiting;
using BenchmarkDotNet.Attributes;
using Lari.AI.Distribution.Redis.RateLimiting;
using StackExchange.Redis;

namespace Lari.AI.Benchmarks;

/// <summary>
/// What the Redis rate limiter costs per request, against the process-local sliding window it replaces with
/// <c>Lari:RateLimiting:Store=redis</c>: one Lua round trip to Redis against none. The limit is far above the number of requests of a run,
/// so every request is admitted and the numbers are the cost of the check, not of a refusal. The store stays optional: the figures of the
/// Redis arms are the price of a limit that holds across replicas.
/// </summary>
[MemoryDiagnoser]
[BenchmarkCategory("Infra")]
public class RedisRateLimiterBenchmarks : IAsyncDisposable
{
    private ContainerFixture _fixture = null!;
    private IConnectionMultiplexer _redis = null!;
    private RedisSlidingWindowRateLimiter _redisLimiter = null!;
    private SlidingWindowRateLimiter _localLimiter = null!;
    private int _partition;
    private bool _disposed;

    [GlobalSetup]
    public async Task Setup()
    {
        _fixture = new ContainerFixture();
        await _fixture.StartRedisAsync();
        _redis = _fixture.GetRedisMultiplexer();
        _redisLimiter = new RedisSlidingWindowRateLimiter(
            _redis.GetDatabase(), "bench", "partition-" + Guid.NewGuid().ToString("N"), 100_000_000, TimeSpan.FromMinutes(1), 4);
        _localLimiter = new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
        {
            PermitLimit = 100_000_000,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 4,
            QueueLimit = 0
        });
    }

    /// <summary>The process-local sliding window: what <c>Store=process</c> does for every request.</summary>
    [Benchmark(Baseline = true)]
    public bool ProcessLocalSlidingWindow()
    {
        using var lease = _localLimiter.AttemptAcquire(1);
        return lease.IsAcquired;
    }

    /// <summary>The Redis sliding window for one partition: one Lua call per request.</summary>
    [Benchmark]
    public async Task<bool> RedisSlidingWindowOnePartition()
    {
        using var lease = await _redisLimiter.AcquireAsync(1);
        return lease.IsAcquired;
    }

    /// <summary>The Redis sliding window over many partitions (every request is a new user): the key creation is included.</summary>
    [Benchmark]
    public async Task<bool> RedisSlidingWindowManyPartitions()
    {
        var partition = Interlocked.Increment(ref _partition);
        using var limiter = new RedisSlidingWindowRateLimiter(
            _redis.GetDatabase(), "bench", "user-" + partition, 100, TimeSpan.FromMinutes(1), 4);
        using var lease = await limiter.AcquireAsync(1);
        return lease.IsAcquired;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _redisLimiter?.Dispose();
        _localLimiter?.Dispose();
        await _fixture.DisposeAsync();
    }
}
