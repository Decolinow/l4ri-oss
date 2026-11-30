using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Runtime.BackgroundActions;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

public class BackgroundActionNotifierSequenceTests
{
    [Fact]
    public async Task TwoNotifiersOnOneRun_NeverShareASequence()
    {
        var h = new BackgroundHarness();
        h.AddTool("send_email", requiresApproval: false);
        var runId = Guid.NewGuid();
        // Two processes: each has its own notifier (and its own local ledger), both draw from one shared allocator.
        var shared = new SharedAllocator();
        var first = new BackgroundActionNotifier(h.Bus, h.EventStore, null, h.Clock, null, new Lari.AI.Runtime.Runs.Infrastructure.InMemory.RunSequenceLedger(), shared);
        var second = new BackgroundActionNotifier(h.Bus, h.EventStore, null, h.Clock, null, new Lari.AI.Runtime.Runs.Infrastructure.InMemory.RunSequenceLedger(), shared);
        var requests = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => h.RequestAsync(runId: runId)));

        await Task.WhenAll(
            Task.Run(async () =>
            {
                foreach (var (action, _) in requests)
                {
                    await first.StartedAsync(action, TestContext.Current.CancellationToken);
                    await first.SucceededAsync(action, TestContext.Current.CancellationToken);
                }
            }, TestContext.Current.CancellationToken),
            Task.Run(async () =>
            {
                foreach (var (action, _) in requests)
                {
                    await second.StartedAsync(action, TestContext.Current.CancellationToken);
                    await second.SucceededAsync(action, TestContext.Current.CancellationToken);
                }
            }, TestContext.Current.CancellationToken));

        var events = await h.EventsOfAsync(runId);
        var sequences = events.Where(e => e.Type is AgentRunEventType.BackgroundActionStarted or AgentRunEventType.BackgroundActionSucceeded)
            .Select(e => e.Sequence).ToList();
        Assert.Equal(40, sequences.Count);
        Assert.Equal(40, sequences.Distinct().Count());
        Assert.Contains(shared.Floors, floor => floor >= 0);
    }

    [Fact]
    public async Task TheFloorPassedToTheAllocatorIsTheHighestOfTheBusAndTheEventHistory()
    {
        var h = new BackgroundHarness();
        h.AddTool("send_email", requiresApproval: false);
        var runId = Guid.NewGuid();
        await h.EventStore.AppendAsync(new AgentRunEvent(AgentRunEventType.RunCompleted, "done", DateTimeOffset.UtcNow)
        {
            RunId = new AgentRunId(runId),
            Sequence = 41
        }, TestContext.Current.CancellationToken);
        var shared = new SharedAllocator();
        var notifier = new BackgroundActionNotifier(h.Bus, h.EventStore, null, h.Clock, null, null, shared);
        var (action, _) = await h.RequestAsync(runId: runId);

        await notifier.StartedAsync(action, TestContext.Current.CancellationToken);

        Assert.Equal([41L], shared.Floors);
        var events = await h.EventsOfAsync(runId);
        Assert.Contains(events, e => e.Type == AgentRunEventType.BackgroundActionStarted && e.Sequence == 42);
    }

    private sealed class SharedAllocator : IRunEventSequenceAllocator
    {
        private readonly object _gate = new();
        private long _value;

        public List<long> Floors { get; } = [];

        public ValueTask<long> NextAsync(AgentRunId runId, long atLeast, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                Floors.Add(atLeast);
                _value = Math.Max(_value, atLeast) + 1;
                return ValueTask.FromResult(_value);
            }
        }
    }
}
