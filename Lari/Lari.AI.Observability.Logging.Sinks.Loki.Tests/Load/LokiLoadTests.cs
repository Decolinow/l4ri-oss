using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests.Load;

/// <summary>
/// Load and back-pressure harness (opt in with <c>LARI_OBS_LOAD=1</c>): 5,000 events per second against a stalled,
/// a slow and a failing fake Loki. Acceptance: the caller's p99 added latency stays under 1 ms, retained memory stays
/// below the queue cap plus a fixed margin, the queue never exceeds its cap, and <c>sent + dropped</c> equals what was produced.
/// </summary>
[Trait("Category", LoadGate.Category)]
public class LokiLoadTests
{
    private const int Rate = 5_000;
    private const double P99BudgetMicroseconds = 1_000;
    private const long MemoryMarginBytes = 32L * 1024 * 1024;

    private static LokiSinkOptions Options() => new()
    {
        Url = new Uri("http://loki.load:3100"),
        ServiceName = "Lari.AI.Load",
        Environment = "load",
        QueueMaxEvents = 10_000,
        QueueMaxBytes = 16L * 1024 * 1024,
        BatchMaxEvents = 1_000,
        BatchMaxWait = TimeSpan.FromMilliseconds(200),
        RequestTimeout = TimeSpan.FromSeconds(30),
        ShutdownTimeout = TimeSpan.FromSeconds(3),
        RetryMaxAttempts = 3,
        RetryInitialDelay = TimeSpan.FromMilliseconds(5),
        RetryMaxDelay = TimeSpan.FromMilliseconds(20),
    };

    private static void Verify(LoadResult result, LokiSinkOptions options)
    {
        Assert.True(result.P99Microseconds < P99BudgetMicroseconds, "caller p99 added latency must stay under 1 ms. " + result);
        Assert.True(result.PeakQueuedEvents <= options.QueueMaxEvents, "the queue exceeded its event cap. " + result);
        Assert.True(result.PeakQueuedBytes <= options.QueueMaxBytes, "the queue exceeded its byte cap. " + result);
        Assert.True(result.RetainedBytes < options.QueueMaxBytes + MemoryMarginBytes, "retained memory exceeded the queue cap plus the margin. " + result);
        Assert.True(result.Sent + result.Dropped == result.Produced, "sent + dropped must equal produced. " + result);
    }

    [LoadFact]
    public async Task StalledLoki_AtFiveThousandEventsPerSecond()
    {
        var options = Options();
        var result = await LoadRunner.RunAsync("stalled", new StalledLoki(), options, Rate, TimeSpan.FromSeconds(LoadGate.Seconds));

        Verify(result, options);
        Assert.Equal(0, result.Sent);
        Assert.True(result.Dropped > 0);
    }

    [LoadFact]
    public async Task SlowLoki_AtFiveThousandEventsPerSecond()
    {
        var options = Options();
        var slow = new SlowLoki(TimeSpan.FromMilliseconds(400));
        var result = await LoadRunner.RunAsync("slow", slow, options, Rate, TimeSpan.FromSeconds(LoadGate.Seconds));

        Verify(result, options);
        Assert.True(slow.Requests > 0);
        Assert.True(result.Sent > 0, "a slow backend still receives events. " + result);
    }

    [LoadFact]
    public async Task FailingLoki_AtFiveThousandEventsPerSecond()
    {
        var options = Options();
        var failing = new FailingLoki();
        var result = await LoadRunner.RunAsync("failing", failing, options, Rate, TimeSpan.FromSeconds(LoadGate.Seconds));

        Verify(result, options);
        Assert.True(failing.Requests > 0);
        Assert.Equal(0, result.Sent);
    }
}
