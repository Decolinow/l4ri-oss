using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests.Load;

public class QueueBoundTests
{
    // Regression: DropNewest used to add to the counters first and compare afterwards, so the queue depth (and the
    // queue_depth gauge) read above the cap while a producer was about to be refused.
    [Fact]
    public void DropNewest_QueueDepthNeverReadsAboveTheCapUnderConcurrentProducers()
    {
        const int cap = 50;
        var stalled = new ScriptedSender(async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new PushResult(PushOutcome.Success, 204);
        });
        using var harness = Harness.Create(
            o =>
            {
                o.QueueMaxEvents = cap;
                o.BatchMaxEvents = 10;
            },
            stalled);

        long peakEvents = 0, peakBytes = 0;
        var done = false;
        var sampler = new Thread(() =>
        {
            while (!Volatile.Read(ref done))
            {
                peakEvents = Math.Max(peakEvents, harness.Sink.QueuedEvents);
                peakBytes = Math.Max(peakBytes, harness.Sink.QueuedBytes);
            }
        }) { IsBackground = true };
        sampler.Start();

        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, worker =>
        {
            for (var i = 0; i < 20_000; i++) harness.Sink.Emit(TestEvents.WithApp("bound " + worker + "/" + i, i));
        });

        Volatile.Write(ref done, true);
        sampler.Join();

        Assert.True(peakEvents <= cap, $"queue depth read {peakEvents} with a cap of {cap}");
        Assert.True(peakBytes <= harness.Options.QueueMaxBytes);
    }
}
