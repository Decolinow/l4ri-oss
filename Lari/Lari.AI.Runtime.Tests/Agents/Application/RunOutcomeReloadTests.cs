using System.Runtime.CompilerServices;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Application;

public sealed class RunOutcomeReloadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ReadRunOutcome_RebuildsTheAnswerFromTheStore_WhenTheBusSignalsAReload()
    {
        var runId = new AgentRunId(Guid.NewGuid());
        var first = Delta(runId, 1, "Hello ");
        var second = Delta(runId, 2, "there");
        var done = Event(AgentRunEventType.RunCompleted, runId, 3, string.Empty);

        var store = new InMemoryAgentRunEventStore();
        await store.AppendAsync(first, Ct);
        await store.AppendAsync(second, Ct);
        await store.AppendAsync(done, Ct);

        // The live stream lost the second delta and the terminal event: it only delivers the first and then the reload signal.
        var bus = new ScriptedBus([
            first,
            new AgentRunEvent(AgentRunEventType.HistoryReloadRequired, string.Empty, DateTimeOffset.UtcNow) { RunId = runId, Sequence = 3 }]);
        var runtime = new InMemoryAgentRuntime(runEventBus: bus, runEventStore: store);

        var (answer, _, _, _) = await runtime.ReadRunOutcomeAsync(runId);

        Assert.Equal("Hello there", answer);
    }

    [Fact]
    public async Task ReadRunOutcome_IgnoresTheReloadSignal_WithoutAnEventStore()
    {
        var runId = new AgentRunId(Guid.NewGuid());
        var bus = new ScriptedBus([
            Delta(runId, 1, "Hi"),
            new AgentRunEvent(AgentRunEventType.HistoryReloadRequired, string.Empty, DateTimeOffset.UtcNow) { RunId = runId, Sequence = 2 },
            Event(AgentRunEventType.RunCompleted, runId, 2, string.Empty)]);
        var runtime = new InMemoryAgentRuntime(runEventBus: bus);

        var (answer, _, _, _) = await runtime.ReadRunOutcomeAsync(runId);

        Assert.Equal("Hi", answer);
    }

    private static AgentRunEvent Delta(AgentRunId runId, long sequence, string text)
        => Event(AgentRunEventType.OutputDeltaProduced, runId, sequence, text);

    private static AgentRunEvent Event(AgentRunEventType type, AgentRunId runId, long sequence, string message)
        => new(type, message, DateTimeOffset.UtcNow) { RunId = runId, Sequence = sequence };

    private sealed class ScriptedBus(IReadOnlyList<AgentRunEvent> events) : IRunEventBus
    {
        public ValueTask PublishAsync(AgentRunEvent runEvent, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask<long> GetLastSequenceAsync(AgentRunId runId, CancellationToken cancellationToken = default) => ValueTask.FromResult(0L);

        public async IAsyncEnumerable<AgentRunEvent> SubscribeAsync(
            AgentRunId runId,
            long? afterSequence = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var runEvent in events)
            {
                yield return runEvent;
            }

        }
    }
}
