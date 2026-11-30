using System.Diagnostics;
using System.Runtime.CompilerServices;
using Serilog;
using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Otlp.Tests;

internal static class LoadGate
{
    public const string EnableVariable = "LARI_OBS_LOAD";
    public const string SecondsVariable = "LARI_OBS_LOAD_SECONDS";
    public const string ReportVariable = "LARI_OBS_LOAD_REPORT";

    public static bool Enabled => Environment.GetEnvironmentVariable(EnableVariable) == "1";

    public static int Seconds =>
        int.TryParse(Environment.GetEnvironmentVariable(SecondsVariable), out var seconds) && seconds > 0 ? seconds : 10;
}

/// <summary>A fact that is skipped unless the load category was switched on with <c>LARI_OBS_LOAD=1</c>.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class LoadFactAttribute : FactAttribute
{
    public LoadFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!LoadGate.Enabled) Skip = $"Load category is off; set {LoadGate.EnableVariable}=1 to run it.";
    }
}

/// <summary>
/// OTLP exporter overflow: a collector that never answers must neither block the caller nor let the
/// export queue grow past its limit. The exporter keeps no drop counter, so the bound is checked on what a
/// released collector finally receives: at most the queue plus the batch already in flight. Each event is counted by its
/// message template text attribute, which appears once per event.
/// </summary>
public class OtlpOverflowTests
{
    private const int QueueLimit = 100;
    private const int BatchSize = 20;

    private static Serilog.Core.Logger CreateLogger(FakeOtlpReceiver receiver) =>
        new LoggerConfiguration()
            .AddOtlpLogSink(new OtlpLogSinkOptions
            {
                Endpoint = new Uri("http://alloy.test:4318"),
                Protocol = OtlpLogSinkOptions.ProtocolHttpProtobuf,
                HttpMessageHandler = receiver,
                QueueLimit = QueueLimit,
                BatchSizeLimit = BatchSize,
                BufferingTimeLimit = TimeSpan.FromMilliseconds(20),
            })
            .CreateLogger();

    [Fact]
    public async Task StalledCollector_ThousandEvents_NeverBlockAndExportAtMostTheQueueBound()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new FakeOtlpReceiver(hold);
        var logger = CreateLogger(receiver);

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 1_000; i++) logger.Information("overflow-event {Index}", i);
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "emitting never waits for the collector, took " + watch.Elapsed);

        hold.SetResult();
        await Task.Run(logger.Dispose);

        var exported = Bytes.Count(receiver.Requests, "{index}");
        Assert.True(exported > 0, "the collector got what fitted");
        Assert.True(exported <= QueueLimit + 2 * BatchSize, $"at most the queue plus the in-flight batches is exported, exported {exported}");
    }

    [LoadFact]
    [Trait("Category", "Load")]
    public async Task StalledCollector_AtFiveThousandEventsPerSecond_KeepsCallerLatencyAndMemoryBounded()
    {
        const int rate = 5_000;
        var seconds = LoadGate.Seconds;
        var produced = rate * seconds;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = new FakeOtlpReceiver(hold);
        var logger = CreateLogger(receiver);
        var latencies = new long[produced];

        var baseline = GC.GetTotalMemory(forceFullCollection: true);
        await Task.Factory.StartNew(
            () =>
            {
                var ticksPerEvent = Stopwatch.Frequency / (double)rate;
                var start = Stopwatch.GetTimestamp();
                for (var i = 0; i < produced; i++)
                {
                    var due = start + (long)(i * ticksPerEvent);
                    var spin = new SpinWait();
                    while (Stopwatch.GetTimestamp() < due) spin.SpinOnce(sleep1Threshold: -1);

                    var before = Stopwatch.GetTimestamp();
                    logger.Information("overflow-event {Index}", i);
                    latencies[i] = Stopwatch.GetTimestamp() - before;
                }
            },
            TaskCreationOptions.LongRunning);
        var retained = Math.Max(0, GC.GetTotalMemory(forceFullCollection: true) - baseline);

        hold.SetResult();
        await Task.Run(logger.Dispose);

        Array.Sort(latencies);
        var p99 = latencies[(int)Math.Ceiling(latencies.Length * 0.99) - 1] * 1_000_000d / Stopwatch.Frequency;
        var exported = Bytes.Count(receiver.Requests, "{index}");
        var line = $"otlp-stalled: produced={produced} exported={exported} p99={p99:F1}us retainedBytes={retained}";
        var report = Environment.GetEnvironmentVariable(LoadGate.ReportVariable);
        if (!string.IsNullOrWhiteSpace(report)) await File.AppendAllTextAsync(report, line + Environment.NewLine);

        Assert.True(p99 < 1_000, "caller p99 added latency must stay under 1 ms. " + line);
        Assert.True(retained < 32L * 1024 * 1024, "retained memory must stay near the queue bound. " + line);
        Assert.True(exported <= QueueLimit + 2 * BatchSize, "the export queue is bounded. " + line);
    }
}
