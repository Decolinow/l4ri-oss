using Lari.AI.Core.Runs.Domain;
using Lari.AI.Runtime.Agents.Application;
using Lari.AI.Runtime.Runs.Infrastructure.InMemory;
using Xunit;

namespace Lari.AI.Runtime.Tests.BackgroundActions;

/// <summary>
/// The events a background action publishes on its run's stream (decision, start, end) must not share a sequence with the events a
/// live run emits at the same time: the stores do not dedupe on it and a client reconnecting with an after-sequence cursor would skip one.
/// </summary>
public class BackgroundActionSequenceTests
{
    [Fact]
    public async Task NotifierEventsAndALiveRunsEventsNeverShareASequence()
    {
        var h = new BackgroundHarness();
        h.AddTool("send_email", requiresApproval: false);
        var runId = Guid.NewGuid();
        var run = new AgentRunId(runId);

        // The live run: seeded once from the bus, then numbering its own events while actions are being published.
        var seq = new RunSequencer(RunSequenceLedger.Default.For(run), await h.Bus.GetLastSequenceAsync(run, TestContext.Current.CancellationToken));
        var runSequences = new List<long>();
        var runTask = Task.Run(async () =>
        {
            for (var i = 0; i < 300; i++)
            {
                var number = await seq.NextAsync();
                lock (runSequences)
                {
                    runSequences.Add(number);
                }

                await h.Bus.PublishAsync(new AgentRunEvent(AgentRunEventType.OutputDeltaProduced, "x", DateTimeOffset.UtcNow)
                {
                    RunId = run,
                    Sequence = number
                }, TestContext.Current.CancellationToken);
                if (i % 7 == 0)
                {
                    await Task.Yield();
                }
            }
        }, TestContext.Current.CancellationToken);

        var requests = Enumerable.Range(0, 20).Select(_ => h.RequestAsync(runId: runId)).ToArray();
        var actions = await Task.WhenAll(requests);
        foreach (var (action, _) in actions)
        {
            await h.Notifier.StartedAsync(action, TestContext.Current.CancellationToken);
            await h.Notifier.SucceededAsync(action, TestContext.Current.CancellationToken);
        }

        await runTask;

        var published = new List<AgentRunEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var evt in h.Bus.SubscribeAsync(run, 0, timeout.Token))
        {
            published.Add(evt);
            if (published.Count >= 340)
            {
                break;
            }
        }

        Assert.Equal(300 + 40, published.Count);
        var sequences = published.Select(e => e.Sequence).ToList();
        Assert.Equal(sequences.Count, sequences.Distinct().Count());
        Assert.Equal(sequences.Count, sequences.Max());
        Assert.Equal(1, sequences.Min());
        Assert.Equal(40, published.Count(e => e.Type is AgentRunEventType.BackgroundActionStarted or AgentRunEventType.BackgroundActionSucceeded));
    }

    [Fact]
    public async Task EventsPublishedAfterTheRunsLastEventContinueFromTheEventHistory()
    {
        var h = new BackgroundHarness();
        h.AddTool("send_email", requiresApproval: false);
        var runId = Guid.NewGuid();
        await h.EventStore.AppendAsync(new AgentRunEvent(AgentRunEventType.RunCompleted, "done", DateTimeOffset.UtcNow)
        {
            RunId = new AgentRunId(runId),
            Sequence = 41
        }, TestContext.Current.CancellationToken);

        var (action, _) = await h.RequestAsync(runId: runId);
        await h.Notifier.StartedAsync(action, TestContext.Current.CancellationToken);

        var events = await h.EventsOfAsync(runId);
        Assert.Contains(events, e => e.Type == AgentRunEventType.BackgroundActionStarted && e.Sequence == 42);
    }

    [Fact]
    public void LedgerCounterNeverLowersAndHandsOutEveryNumberOnce()
    {
        var counter = new RunSequenceLedger().For(new AgentRunId(Guid.NewGuid()));
        counter.EnsureAtLeast(10);
        counter.EnsureAtLeast(3);
        var results = new long[8_000];
        var index = -1;
        Parallel.For(0, 8, _ =>
        {
            for (var i = 0; i < 1_000; i++)
            {
                results[Interlocked.Increment(ref index)] = counter.Next();
            }
        });

        Assert.Equal(results.Length, results.Distinct().Count());
        Assert.Equal(11, results.Min());
        Assert.Equal(8_010, results.Max());
    }
}
