using BenchmarkDotNet.Attributes;
using Lari.AI.Distribution.Redis.Locks;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("Infra")]
public class DistributedLockContentionBenchmarks : IAsyncDisposable
{
    [Params(2, 5, 10)]
    public int ContenderCount { get; set; }

    private ContainerFixture _fixture = null!;
    private RedisDistributedLockService _lockService = null!;
    private bool _disposed;

    [GlobalSetup]
    public async Task Setup()
    {
        _fixture = new ContainerFixture();
        await _fixture.StartRedisAsync();
        var redis = _fixture.GetRedisMultiplexer();
        _lockService = new RedisDistributedLockService(redis);
    }

    [Benchmark(Baseline = true)]
    public async Task SingleContender()
    {
        var handle = await _lockService.AcquireLockAsync("single-test", TimeSpan.FromSeconds(30));
        if (handle is not null)
            await handle.ReleaseAsync();
    }

    [Benchmark]
    public async Task ContentionRace()
    {
        var key = $"contention-{Guid.NewGuid():N}";
        int acquired = 0;
        var tasks = new Task[ContenderCount];

        for (int i = 0; i < ContenderCount; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                var handle = await _lockService.AcquireLockAsync(key, TimeSpan.FromSeconds(30));
                if (handle is not null)
                {
                    Interlocked.Increment(ref acquired);
                    await handle.ReleaseAsync();
                }
            });
        }

        await Task.WhenAll(tasks);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _fixture.DisposeAsync();
    }
}
