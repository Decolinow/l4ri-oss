using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;


namespace Lari.AI.Benchmarks;

/// <summary>
/// The idempotency round trip (<c>TryBeginAsync</c> → invoke → <c>CompleteAsync</c>)
/// guards every tool call in <c>InMemoryAgentRuntime.InvokeAuthorizedToolAsync</c>.
/// This benchmarks the in-memory adapter only — Mongo/Redis-backed adapters
/// add network round-trip latency that a local microbenchmark can't
/// represent honestly; that cost belongs in a live-infra load test, not
/// here (see the current capability scope on this slice's scope).
/// </summary>
[MemoryDiagnoser]
public class IdempotencyStoreBenchmarks
{
    private InMemoryRunStepIdempotencyStore _store = null!;
    private AgentRunId _runId = null!;

    [IterationSetup]
    public void IterationSetup()
    {
        _store = new InMemoryRunStepIdempotencyStore();
        _runId = AgentRunId.Create();
    }

    [Benchmark(Baseline = true)]
    public async Task<bool> TryBeginAsync_FirstCall()
        => await _store.TryBeginAsync(_runId, "tool_call", "call-1");

    [Benchmark]
    public async Task FullRoundTrip_BeginCompleteGet()
    {
        await _store.TryBeginAsync(_runId, "tool_call", "call-1");
        await _store.CompleteAsync(_runId, "tool_call", "call-1", "{\"result\":\"ok\"}", isError: false);
        await _store.GetAsync(_runId, "tool_call", "call-1");
    }

    [Benchmark]
    public async Task<bool> TryBeginAsync_DuplicateDetection()
    {
        await _store.TryBeginAsync(_runId, "tool_call", "call-1");
        return await _store.TryBeginAsync(_runId, "tool_call", "call-1");
    }
}
