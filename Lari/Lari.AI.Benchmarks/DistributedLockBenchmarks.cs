using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Distribution.Redis.Locks;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("Infra")]
public class DistributedLockBenchmarks : IAsyncDisposable
{
    private ContainerFixture _fixture = null!;
    private RedisDistributedLockService _lockService = null!;
    private IDistributedLockHandle _heldLock = null!;
    private bool _disposed;

    [GlobalSetup]
    public async Task Setup()
    {
        _fixture = new ContainerFixture();
        await _fixture.StartRedisAsync();
        var redis = _fixture.GetRedisMultiplexer();
        _lockService = new RedisDistributedLockService(redis);
        _heldLock = (await _lockService.AcquireLockAsync("bench-lock"))!;
    }

    [Benchmark(Baseline = true)]
    public async Task AcquireLock()
        => await _lockService.AcquireLockAsync("acquire-test");

    [Benchmark]
    public async Task RenewLock()
        => await _heldLock.RenewAsync();

    [Benchmark]
    public async Task ReleaseLock()
        => await _heldLock.ReleaseAsync();

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_heldLock is not null)
            await _heldLock.ReleaseAsync();
        await _fixture.DisposeAsync();
    }
}
