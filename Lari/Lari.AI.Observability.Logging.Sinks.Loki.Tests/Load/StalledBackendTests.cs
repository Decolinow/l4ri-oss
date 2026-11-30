using System.Diagnostics;
using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests.Load;

/// <summary>The short, deterministic back-pressure check of the default suite: 1,000 events, a Loki that never answers.</summary>
public class StalledBackendTests
{
    private const int Produced = 1_000;
    private const int QueueMax = 200;
    private const int BatchMax = 50;

    [Fact]
    public void StalledBackend_NeverBlocksTheCallerKeepsTheQueueBoundedAndAccountsForEveryEvent()
    {
        var stalled = new ScriptedSender(async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new PushResult(PushOutcome.Success, 204);
        });
        using var harness = Harness.Create(
            o =>
            {
                o.QueueMaxEvents = QueueMax;
                o.BatchMaxEvents = BatchMax;
            },
            stalled);

        long peakEvents = 0;
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < Produced; i++)
        {
            harness.Sink.Emit(TestEvents.WithApp("stalled-event " + i, i));
            peakEvents = Math.Max(peakEvents, harness.Sink.QueuedEvents);
        }

        watch.Stop();
        var queuedBeforeShutdown = harness.Sink.QueuedEvents;

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "emitting never waits for the backend, took " + watch.Elapsed);
        Assert.True(peakEvents <= QueueMax, $"the queue never exceeds its cap, peak {peakEvents}");
        Assert.True(queuedBeforeShutdown <= QueueMax);

        // At most one batch is in flight and the queue is full, so everything else was dropped at the door.
        Assert.True(harness.Capture.Total("lari.logs.loki.dropped:queue_full") >= Produced - QueueMax - BatchMax);

        harness.Shutdown();

        Assert.Equal(0, harness.Capture.Total("lari.logs.loki.sent"));
        var dropped = harness.Capture.SumStartingWith("lari.logs.loki.dropped");
        Assert.Equal(Produced, harness.Capture.Total("lari.logs.loki.sent") + dropped);
        Assert.Equal(Produced, harness.Capture.Total("lari.logs.loki.dropped:queue_full") + harness.Capture.Total("lari.logs.loki.dropped:shutdown"));
        Assert.True(stalled.Calls <= 1, "the stalled backend saw a single push attempt, " + stalled.Calls);
    }
}
