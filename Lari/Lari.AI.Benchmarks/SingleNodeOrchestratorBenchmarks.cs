using BenchmarkDotNet.Attributes;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.CompilerServices;

namespace Lari.AI.Benchmarks;

[MemoryDiagnoser]
public class SingleNodeOrchestratorBenchmarks
{
    private SingleNodeAgentRunOrchestrator _orchestrator = null!;
    private AgentRunId _runId = null!;

    [GlobalSetup]
    public void Setup()
    {
        _runId = AgentRunId.Create();
        var agent = AgentDefinitions.CreateDefault("test-agent", "test");
        var run = new AgentRun(
            _runId, agent.Id, agent.VersionId,
            AgentRunState.Created, "input", "tenant-1", DateTimeOffset.UtcNow)
        {
            SessionId = "session-1",
            UserId = "user-1"
        };

        var runStore = new InMemoryRunStore();
        runStore.CreateAsync(run).AsTask().Wait();

        var runtime = new StubRuntime(run);
        _orchestrator = new SingleNodeAgentRunOrchestrator(
            runtime, runStore, NullLogger<SingleNodeAgentRunOrchestrator>.Instance);
    }

    [Benchmark(Baseline = true)]
    public async Task ProcessRunAsync()
    {
        await foreach (var _ in _orchestrator.ProcessRunAsync(_runId, string.Empty))
        {
        }
    }

    private sealed class StubRuntime : IAgentRuntime
    {
        private readonly AgentRun _run;
        public StubRuntime(AgentRun run) => _run = run;

        public async IAsyncEnumerable<AgentRunEvent> RunAsync(
            AgentRunRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new AgentRunEvent(AgentRunEventType.RunStarted, "started", DateTimeOffset.UtcNow)
            {
                RunId = _run.Id,
                Sequence = 1
            };
            yield return new AgentRunEvent(AgentRunEventType.RunCompleted, "completed", DateTimeOffset.UtcNow)
            {
                RunId = _run.Id,
                Sequence = 2
            };
            await Task.Yield();
        }

        public IAsyncEnumerable<AgentRunEvent> ResumeAsync(
            AgentRunId runId, string tenantId, CancellationToken cancellationToken = default)
            => RunAsync(new AgentRunRequest(new AgentId(Guid.Empty), "") { TenantId = string.Empty }, cancellationToken);

        public Task ApproveToolAsync(AgentRunId runId, string tenantId, string toolCallId, string? decidedBy = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RejectToolAsync(AgentRunId runId, string tenantId, string toolCallId, string? reason = null, string? decidedBy = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
