using System.Diagnostics.Metrics;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests;

internal sealed class Harness : IDisposable
{
    private readonly Meter _meter = new("lari-loki-test-" + Guid.NewGuid());
    private LokiSink? _sink;

    private Harness(LokiSinkOptions options, ScriptedSender sender)
    {
        Options = options;
        Sender = sender;
        Capture = new MetricCapture(_meter);
        var metrics = new LokiSinkMetrics(() => _sink?.QueuedEvents ?? 0, _meter);
        _sink = new LokiSink(options, sender, Time, metrics);
    }

    public ManualTimeProvider Time { get; } = new();

    public LokiSinkOptions Options { get; }

    public ScriptedSender Sender { get; }

    public MetricCapture Capture { get; }

    public LokiSink Sink => _sink ?? throw new ObjectDisposedException(nameof(Harness));

    public static LokiSinkOptions DefaultOptions() => new()
    {
        Url = new Uri("http://loki:3100"),
        ServiceName = "Lari.AI.Api",
        Environment = "test",
    };

    public static Harness Create(Action<LokiSinkOptions>? configure = null, ScriptedSender? sender = null)
    {
        var options = DefaultOptions();
        configure?.Invoke(options);
        return new Harness(options, sender ?? new ScriptedSender());
    }

    // The sink waits for its shutdown deadline on the injected clock, which a test clock never reaches by itself.
    internal void Shutdown()
    {
        if (_sink is null) return;
        var closing = Task.Run(_sink.Dispose);
        // The advance only reaches a deadline timer that already exists. A single advance after a fixed real-time wait
        // can run before a slow pool thread has even started the shutdown (the timer is created later and never fires,
        // and the test then reads counters the shutdown has not written yet), so the clock is advanced again every pass
        // until the shutdown has finished. The bound only fails a defect.
        var waited = System.Diagnostics.Stopwatch.StartNew();
        var grace = TimeSpan.FromMilliseconds(500);
        while (!closing.Wait(grace))
        {
            grace = TimeSpan.FromMilliseconds(100);
            Time.Advance(Options.ShutdownTimeout + TimeSpan.FromSeconds(1));
            if (waited.Elapsed > TimeSpan.FromSeconds(60))
            {
                throw new TimeoutException("The sink did not finish shutting down within 60 s of real time.");
            }
        }

        _sink = null;
    }

    public void Dispose()
    {
        Shutdown();
        Capture.Dispose();
        _meter.Dispose();
    }
}
