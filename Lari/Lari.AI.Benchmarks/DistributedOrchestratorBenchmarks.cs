using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Runs;
using Lari.AI.Distribution.Redis.Locks;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("Infra")]
public class DistributedOrchestratorBenchmarks : IAsyncDisposable
{
    [Params(2, 5, 10)]
    public int ContenderCount { get; set; }

    private ContainerFixture _fixture = null!;
    private RedisDistributedLockService _lockService = null!;
    private MongoRunCheckpointStore _checkpointStore = null!;
    private bool _disposed;

    [GlobalSetup]
    public async Task Setup()
    {
        _fixture = new ContainerFixture();
        await _fixture.StartRedisAsync();
        await _fixture.StartMongoAsync();
        var redis = _fixture.GetRedisMultiplexer();
        _lockService = new RedisDistributedLockService(redis);
        var db = _fixture.GetMongoDatabase();
        _checkpointStore = new MongoRunCheckpointStore(db);
        await _checkpointStore.MigrateAsync(default);
    }

    [Benchmark(Baseline = true)]
    public async Task SingleContender()
    {
        var runId = AgentRunId.Create();
        var lockKey = $"run_lock:{runId.Value}";
        var handle = await _lockService.AcquireLockAsync(lockKey, TimeSpan.FromMinutes(5));
        if (handle is not null)
        {
            await _checkpointStore.UpsertAsync(
                new AgentRunCheckpoint(runId, AgentRunState.Running, 0, DateTimeOffset.UtcNow));
            await _checkpointStore.UpsertAsync(
                new AgentRunCheckpoint(runId, AgentRunState.Running, 1, DateTimeOffset.UtcNow)
                {
                    LastEventType = AgentRunEventType.RunStarted
                });
            await _checkpointStore.UpsertAsync(
                new AgentRunCheckpoint(runId, AgentRunState.Completed, 2, DateTimeOffset.UtcNow)
                {
                    LastEventType = AgentRunEventType.RunCompleted
                });
            await handle.ReleaseAsync();
        }
    }

    [Benchmark]
    public async Task ContentionRace()
    {
        var runId = AgentRunId.Create();
        var lockKey = $"run_lock:{runId.Value}";
        int acquired = 0;
        var tasks = new Task[ContenderCount];

        for (int i = 0; i < ContenderCount; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                var handle = await _lockService.AcquireLockAsync(lockKey, TimeSpan.FromMinutes(5));
                if (handle is not null)
                {
                    Interlocked.Increment(ref acquired);
                    await _checkpointStore.UpsertAsync(
                        new AgentRunCheckpoint(runId, AgentRunState.Running, 0, DateTimeOffset.UtcNow));
                    await _checkpointStore.UpsertAsync(
                        new AgentRunCheckpoint(runId, AgentRunState.Running, 1, DateTimeOffset.UtcNow)
                        {
                            LastEventType = AgentRunEventType.RunStarted
                        });
                    await _checkpointStore.UpsertAsync(
                        new AgentRunCheckpoint(runId, AgentRunState.Completed, 2, DateTimeOffset.UtcNow)
                        {
                            LastEventType = AgentRunEventType.RunCompleted
                        });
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
