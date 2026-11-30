using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Runs;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("Infra")]
public class MongoRunCheckpointStoreBenchmarks : IAsyncDisposable
{
    private ContainerFixture _fixture = null!;
    private MongoRunCheckpointStore _store = null!;
    private AgentRunId _runId = null!;
    private AgentRunCheckpoint _checkpoint = null!;
    private bool _disposed;

    [GlobalSetup]
    public async Task Setup()
    {
        _fixture = new ContainerFixture();
        await _fixture.StartMongoAsync();
        var db = _fixture.GetMongoDatabase();
        _store = new MongoRunCheckpointStore(db);
        await _store.MigrateAsync(default);
        _runId = AgentRunId.Create();

        _checkpoint = new AgentRunCheckpoint(
            _runId, AgentRunState.Running,
            LastSequence: 1,
            UpdatedAt: DateTimeOffset.UtcNow)
        {
            LastEventType = AgentRunEventType.RunStarted,
            LastMessage = string.Empty
        };

        await _store.UpsertAsync(_checkpoint);
    }

    [Benchmark(Baseline = true)]
    public async Task Upsert()
    {
        var cp = new AgentRunCheckpoint(
            _runId, AgentRunState.Completed,
            LastSequence: 2,
            UpdatedAt: DateTimeOffset.UtcNow);
        await _store.UpsertAsync(cp);
    }

    [Benchmark]
    public async Task Get()
        => await _store.GetAsync(_runId);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _fixture.DisposeAsync();
    }
}
