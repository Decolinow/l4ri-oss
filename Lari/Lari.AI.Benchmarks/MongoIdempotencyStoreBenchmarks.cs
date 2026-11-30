using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Persistence.MongoDB.Runs;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
[BenchmarkCategory("Infra")]
public class MongoIdempotencyStoreBenchmarks : IAsyncDisposable
{
    private ContainerFixture _fixture = null!;
    private MongoRunStepIdempotencyStore _store = null!;
    private AgentRunId _runId = null!;
    private bool _disposed;

    [GlobalSetup]
    public async Task Setup()
    {
        _fixture = new ContainerFixture();
        await _fixture.StartMongoAsync();
        var db = _fixture.GetMongoDatabase();
        _store = new MongoRunStepIdempotencyStore(db);
        await _store.MigrateAsync(default);
        _runId = AgentRunId.Create();

        await _store.TryBeginAsync(_runId, "tool", "call-1");
    }

    [Benchmark(Baseline = true)]
    public async Task TryBegin()
        => await _store.TryBeginAsync(_runId, "tool", "call-new");

    [Benchmark]
    public async Task CompleteStep()
        => await _store.CompleteAsync(_runId, "tool", "call-1", "response", false);

    [Benchmark]
    public async Task GetStep()
        => await _store.GetAsync(_runId, "tool", "call-1");

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _fixture.DisposeAsync();
    }
}
