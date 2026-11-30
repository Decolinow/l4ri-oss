using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests;

internal sealed class RecordingDiagnostics : ILokiDiagnostics
{
    private readonly List<(string Category, string Message)> _messages = [];

    public IReadOnlyList<(string Category, string Message)> Messages
    {
        get
        {
            lock (_messages) return _messages.ToArray();
        }
    }

    public void Warn(string category, string message)
    {
        lock (_messages) _messages.Add((category, message));
    }
}

internal sealed class DictionarySecrets(Dictionary<string, string> values) : ILokiSecretResolver
{
    public string? Resolve(string name) => values.GetValueOrDefault(name);
}

public class RetryTests
{
    private static readonly PushResult Ok = new(PushOutcome.Success, 204);
    private static PushResult Status(int code, TimeSpan? retryAfter = null) =>
        new(code is 429 or >= 500 ? PushOutcome.Retryable : PushOutcome.Rejected, code, retryAfter);

    private sealed class Rig
    {
        public Rig(Func<int, PushResult> script, Action<LokiSinkOptions>? configure = null, double jitter = 1.0)
        {
            var options = Harness.DefaultOptions();
            configure?.Invoke(options);
            Inner = new ScriptedSender((attempt, _, _) => Task.FromResult(script(attempt)));
            Diagnostics = new RecordingDiagnostics();
            Retrying = new LokiRetryingSender(Inner, options, Time, () => Interlocked.Increment(ref Retries), Diagnostics, () => jitter);
        }

        public ManualTimeProvider Time { get; } = new();

        public ScriptedSender Inner { get; }

        public RecordingDiagnostics Diagnostics { get; }

        public LokiRetryingSender Retrying { get; }

        public int Retries;
    }

    [Fact]
    public async Task Success_IsNotRetried()
    {
        var rig = new Rig(_ => Ok);

        var result = await rig.Retrying.SendAsync([1], CancellationToken.None);

        Assert.Equal(PushOutcome.Success, result.Outcome);
        Assert.Equal(1, rig.Inner.Calls);
        Assert.Equal(0, rig.Retries);
    }

    [Fact]
    public async Task TooManyRequests_HonorsRetryAfterBeforeTheSecondAttempt()
    {
        var rig = new Rig(attempt => attempt == 1 ? Status(429, TimeSpan.FromSeconds(7)) : Ok);

        var send = rig.Retrying.SendAsync([1], CancellationToken.None);
        await Wait.TimerAsync(rig.Time);

        rig.Time.Advance(TimeSpan.FromSeconds(6.9));
        await Task.Delay(50);
        Assert.Equal(1, rig.Inner.Calls);

        rig.Time.Advance(TimeSpan.FromSeconds(0.2));
        var result = await send;
        Assert.Equal(PushOutcome.Success, result.Outcome);
        Assert.Equal(2, rig.Inner.Calls);
        Assert.Equal(1, rig.Retries);
    }

    [Fact]
    public async Task ServerErrors_BackOffExponentiallyUntilTheFifthAttemptSucceeds()
    {
        var rig = new Rig(attempt => attempt < 5 ? Status(500) : Ok);

        var send = rig.Retrying.SendAsync([1], CancellationToken.None);
        foreach (var seconds in new[] { 1, 2, 4, 8 })
        {
            await Wait.TimerAsync(rig.Time);
            var before = rig.Inner.Calls;
            rig.Time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
            await Task.Delay(30);
            Assert.Equal(before, rig.Inner.Calls);
            rig.Time.Advance(TimeSpan.FromMilliseconds(1));
            await Wait.UntilAsync(() => rig.Inner.Calls == before + 1, "the next attempt");
        }

        var result = await send;
        Assert.Equal(PushOutcome.Success, result.Outcome);
        Assert.Equal(5, rig.Inner.Calls);
        Assert.Equal(4, rig.Retries);
    }

    [Fact]
    public async Task PersistentServerErrors_StopAfterMaxAttemptsAndReportOnce()
    {
        var rig = new Rig(_ => Status(503));

        var send = rig.Retrying.SendAsync([1], CancellationToken.None);
        for (var i = 1; i <= 4; i++)
        {
            await Wait.UntilAsync(() => rig.Inner.Calls == i, "attempt " + i);
            await Wait.TimerAsync(rig.Time);
            rig.Time.Advance(TimeSpan.FromSeconds(60));
        }

        var result = await send;
        Assert.Equal(PushOutcome.Retryable, result.Outcome);
        Assert.Equal(5, rig.Inner.Calls);
        Assert.Equal(4, rig.Retries);
        Assert.Equal("unavailable", Assert.Single(rig.Diagnostics.Messages).Category);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(413)]
    public async Task ClientErrors_AreFinalAndNotRetried(int status)
    {
        var rig = new Rig(_ => Status(status));

        var result = await rig.Retrying.SendAsync([1], CancellationToken.None);

        Assert.Equal(PushOutcome.Rejected, result.Outcome);
        Assert.Equal(1, rig.Inner.Calls);
        Assert.Equal(0, rig.Retries);
        var message = Assert.Single(rig.Diagnostics.Messages);
        Assert.Equal("rejected", message.Category);
        Assert.Contains(status.ToString(), message.Message);
    }

    [Fact]
    public async Task TimeoutOrNetworkFailureWithoutStatus_IsRetried()
    {
        var rig = new Rig(attempt => attempt == 1 ? new PushResult(PushOutcome.Retryable) : Ok);

        var send = rig.Retrying.SendAsync([1], CancellationToken.None);
        await Wait.TimerAsync(rig.Time);
        rig.Time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(PushOutcome.Success, (await send).Outcome);
        Assert.Equal(1, rig.Retries);
    }

    [Fact]
    public async Task DnsFailureFromTheHttpSender_IsRetried()
    {
        var handler = new RecordingHandler((_, attempt) => attempt == 1
            ? throw new HttpRequestException(HttpRequestError.NameResolutionError, "name resolution failed")
            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));
        var options = Harness.DefaultOptions();
        using var client = new HttpClient(handler);
        var time = new ManualTimeProvider();
        var retries = 0;
        var sender = new LokiRetryingSender(new LokiHttpSender(client, options), options, time, () => retries++, new RecordingDiagnostics(), () => 1.0);

        var send = sender.SendAsync([1], CancellationToken.None);
        await Wait.TimerAsync(time);
        time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(PushOutcome.Success, (await send).Outcome);
        Assert.Equal(1, retries);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task CancellationDuringBackoff_StopsTheRetryLoop()
    {
        var rig = new Rig(_ => Status(500));
        using var cts = new CancellationTokenSource();

        var send = rig.Retrying.SendAsync([1], cts.Token);
        await Wait.TimerAsync(rig.Time);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send);
    }

    [Theory]
    [InlineData(1, 1.0, 1000)]
    [InlineData(2, 1.0, 2000)]
    [InlineData(5, 1.0, 16000)]
    [InlineData(6, 1.0, 30000)]
    [InlineData(20, 1.0, 30000)]
    [InlineData(1, 0.0, 500)]
    [InlineData(3, 0.0, 2000)]
    [InlineData(1, 0.5, 750)]
    public void Backoff_DoublesWithJitterAndIsCappedAtMaxDelay(int attempt, double jitter, double expectedMilliseconds)
    {
        var rig = new Rig(_ => Ok, jitter: jitter);

        Assert.Equal(expectedMilliseconds, rig.Retrying.DelayFor(attempt, null).TotalMilliseconds);
    }

    [Fact]
    public void RetryAfter_BeyondTheCapIsLimitedAndSmallerThanBackoffIsIgnored()
    {
        var rig = new Rig(_ => Ok);

        Assert.Equal(LokiRetryingSender.MaxRetryAfter, rig.Retrying.DelayFor(1, TimeSpan.FromHours(2)));
        Assert.Equal(TimeSpan.FromSeconds(1), rig.Retrying.DelayFor(1, TimeSpan.FromMilliseconds(10)));
    }

    [Fact]
    public async Task Sink_CountersMatchTheInjectedFailuresExactly()
    {
        // Batch 1: 500 x4 then 200 (3 events). Batch 2: 400 (2 events). Batch 3: 500 x5 (1 event).
        var time = new ManualTimeProvider();
        var diagnostics = new RecordingDiagnostics();
        var options = Harness.DefaultOptions();
        var script = new Dictionary<int, PushResult>();
        var inner = new ScriptedSender((attempt, body, _) =>
        {
            var current = PushPayload.Messages(body).First();
            if (current.StartsWith("a", StringComparison.Ordinal)) return Task.FromResult(attempt <= 4 ? Status(500) : Ok);
            if (current.StartsWith("b", StringComparison.Ordinal)) return Task.FromResult(Status(400));
            return Task.FromResult(Status(500));
        });
        using var meter = new System.Diagnostics.Metrics.Meter("lari-loki-retry-" + Guid.NewGuid());
        using var capture = new MetricCapture(meter);
        LokiSink? sink = null;
        var metrics = new LokiSinkMetrics(() => sink?.QueuedEvents ?? 0, meter);
        var retrying = new LokiRetryingSender(inner, options, time, metrics.Retried, diagnostics, () => 1.0);
        sink = new LokiSink(options, retrying, time, metrics);

        for (var i = 0; i < 3; i++) sink.Emit(TestEvents.WithApp("a" + i, i));
        var flush = sink.FlushAsync();
        await DriveClock(time, flush);
        sink.Emit(TestEvents.WithApp("b0", 10));
        sink.Emit(TestEvents.WithApp("b1", 11));
        flush = sink.FlushAsync();
        await DriveClock(time, flush);
        sink.Emit(TestEvents.WithApp("c0", 20));
        flush = sink.FlushAsync();
        await DriveClock(time, flush);

        Assert.Equal(3, capture.Total("lari.logs.loki.sent"));
        Assert.Equal(4 + 4, capture.Total("lari.logs.loki.retries"));
        Assert.Equal(2, capture.Total("lari.logs.loki.dropped:rejected"));
        Assert.Equal(1, capture.Total("lari.logs.loki.dropped:retries_exhausted"));
        Assert.Equal(3, capture.Total("lari.logs.loki.batch_duration"));
        sink.Dispose();
    }

    private static async Task DriveClock(ManualTimeProvider time, Task until)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!until.IsCompleted)
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("clock drive timed out");
            if (time.ActiveTimers > 0) time.Advance(TimeSpan.FromSeconds(31));
            await Task.Delay(5);
        }

        await until;
    }
}

public class AuthAndTransportTests
{
    private static LokiSinkOptions Options(Action<LokiSinkOptions> configure)
    {
        var options = Harness.DefaultOptions();
        configure(options);
        return options;
    }

    private static async Task<(HttpRequestMessage Request, byte[] Body)> PushOneAsync(LokiSinkOptions options, LokiSinkDependencies dependencies)
    {
        var handler = new RecordingHandler();
        dependencies.Handler = handler;
        using var sink = new LokiSink(options, dependencies);
        sink.Emit(TestEvents.WithApp("hello"));
        await sink.FlushAsync();
        return Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Basic_SendsTheBase64OfTheResolvedSecret()
    {
        var options = Options(o => { o.AuthScheme = LokiAuthScheme.Basic; o.AuthSecretName = "LOKI_AUTH"; });

        var (request, _) = await PushOneAsync(options, new LokiSinkDependencies
        {
            Secrets = new DictionarySecrets(new() { ["LOKI_AUTH"] = "lari:s3cr3t" }),
        });

        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal("lari:s3cr3t", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)));
    }

    [Fact]
    public async Task Bearer_SendsTheResolvedToken()
    {
        var options = Options(o => { o.AuthScheme = LokiAuthScheme.Bearer; o.AuthSecretName = "LOKI_TOKEN"; });

        var (request, _) = await PushOneAsync(options, new LokiSinkDependencies
        {
            Secrets = new DictionarySecrets(new() { ["LOKI_TOKEN"] = "tok-123" }),
        });

        Assert.Equal(new AuthenticationHeaderValue("Bearer", "tok-123"), request.Headers.Authorization);
    }

    [Fact]
    public async Task NoAuth_SendsNoAuthorizationHeader()
    {
        var (request, _) = await PushOneAsync(Options(_ => { }), new LokiSinkDependencies());

        Assert.Null(request.Headers.Authorization);
    }

    [Fact]
    public void MissingSecret_DisablesTheSinkWithExactlyOneWarningThatNamesTheKeyOnly()
    {
        var diagnostics = new RecordingDiagnostics();
        var options = Options(o => { o.AuthScheme = LokiAuthScheme.Basic; o.AuthSecretName = "LOKI_AUTH"; });

        var sink = LokiSink.TryCreate(options, new LokiSinkDependencies
        {
            Secrets = new DictionarySecrets([]),
            Diagnostics = diagnostics,
        });

        Assert.Null(sink);
        var warning = Assert.Single(diagnostics.Messages);
        Assert.Contains("Logging:Loki:Auth:SecretName", warning.Message);
    }

    [Fact]
    public void MissingSecret_ThroughTheConstructorThrowsWithoutThePasswordNeverPrinted()
    {
        var options = Options(o => { o.AuthScheme = LokiAuthScheme.Bearer; o.AuthSecretName = "LOKI_TOKEN"; });

        var ex = Assert.Throws<InvalidOperationException>(
            () => new LokiSink(options, new LokiSinkDependencies { Secrets = new DictionarySecrets([]) }));

        Assert.Contains("Logging:Loki:Auth:SecretName", ex.Message);
    }

    [Fact]
    public void BasicSecretWithoutAColon_DisablesTheSinkWithoutEchoingIt()
    {
        var diagnostics = new RecordingDiagnostics();
        var options = Options(o => { o.AuthScheme = LokiAuthScheme.Basic; o.AuthSecretName = "LOKI_AUTH"; });

        var sink = LokiSink.TryCreate(options, new LokiSinkDependencies
        {
            Secrets = new DictionarySecrets(new() { ["LOKI_AUTH"] = "no-colon-secret-value" }),
            Diagnostics = diagnostics,
        });

        Assert.Null(sink);
        Assert.DoesNotContain("no-colon-secret-value", Assert.Single(diagnostics.Messages).Message);
    }

    [Fact]
    public void AddLokiSink_WithMissingSecret_AddsNoSinkAndWarnsOnce()
    {
        var diagnostics = new RecordingDiagnostics();
        var configuration = OptionsTests.Config(
            ("Logging:Loki:Url", "http://loki:3100"),
            ("Logging:Loki:Auth:Scheme", "Basic"),
            ("Logging:Loki:Auth:SecretName", "LOKI_AUTH_MISSING_FOR_TEST"));

        new Serilog.LoggerConfiguration().AddLokiSink(configuration, diagnostics: diagnostics, secrets: new DictionarySecrets([]));

        Assert.Single(diagnostics.Messages);
    }

    [Fact]
    public async Task RejectedPush_NeverLeaksTheSecretIntoDiagnosticsOrMetricTags()
    {
        var handler = new RecordingHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        var diagnostics = new RecordingDiagnostics();
        var options = Options(o => { o.AuthScheme = LokiAuthScheme.Bearer; o.AuthSecretName = "LOKI_TOKEN"; });
        using var meter = new System.Diagnostics.Metrics.Meter("lari-loki-auth-" + Guid.NewGuid());
        using var capture = new MetricCapture(meter);
        using var sink = new LokiSink(options, new LokiSinkDependencies
        {
            Handler = handler,
            Secrets = new DictionarySecrets(new() { ["LOKI_TOKEN"] = "super-secret-token-value" }),
            Diagnostics = diagnostics,
            Meter = meter,
        });

        sink.Emit(TestEvents.WithApp("hello"));
        await sink.FlushAsync();

        Assert.Equal(1, capture.Total("lari.logs.loki.dropped:rejected"));
        Assert.All(diagnostics.Messages, m => Assert.DoesNotContain("super-secret-token-value", m.Message));
    }

    [Fact]
    public async Task Gzip_IsTheDefaultAndTheBodyDecompressesToTheSamePayload()
    {
        var handler = new RecordingHandler();
        using var sink = new LokiSink(Harness.DefaultOptions(), new LokiSinkDependencies { Handler = handler });

        sink.Emit(TestEvents.WithApp("compressed"));
        await sink.FlushAsync();

        var (request, body) = Assert.Single(handler.Requests);
        Assert.Contains("gzip", request.Content!.Headers.ContentEncoding);
        Assert.Equal(["compressed"], PushPayload.Messages(body));
    }

    [Fact]
    public async Task CompressionNone_SendsPlainJson()
    {
        var handler = new RecordingHandler();
        using var sink = new LokiSink(Options(o => o.Compression = LokiCompression.None), new LokiSinkDependencies { Handler = handler });

        sink.Emit(TestEvents.WithApp("plain"));
        await sink.FlushAsync();

        var (request, body) = Assert.Single(handler.Requests);
        Assert.Empty(request.Content!.Headers.ContentEncoding);
        Assert.StartsWith("{\"streams\"", Encoding.UTF8.GetString(body));
    }

    [Fact]
    public async Task Shutdown_FlushesWithinTheDeadlineEvenWhenTheBackendHangs()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new ScriptedSender(async (_, _, token) =>
        {
            await release.Task.WaitAsync(token);
            return new PushResult(PushOutcome.Success, 204);
        });
        var options = Options(o => o.ShutdownTimeout = TimeSpan.FromMilliseconds(200));
        var sink = new LokiSink(options, sender, TimeProvider.System, metrics: null);
        for (var i = 0; i < 5; i++) sink.Emit(TestEvents.WithApp("e" + i, i));
        await Wait.UntilAsync(() => sender.Calls >= 1, "the first push to start");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        sink.Dispose();
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "dispose honors the deadline");
        release.TrySetResult();
    }

    [Fact]
    public async Task Shutdown_CountsEventsLeftInTheQueueAsDropped()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new ScriptedSender(async (_, _, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return new PushResult(PushOutcome.Success, 204);
        });
        using var meter = new System.Diagnostics.Metrics.Meter("lari-loki-shutdown-" + Guid.NewGuid());
        using var capture = new MetricCapture(meter);
        LokiSink? sink = null;
        var metrics = new LokiSinkMetrics(() => sink?.QueuedEvents ?? 0, meter);
        var options = Options(o => { o.ShutdownTimeout = TimeSpan.FromMilliseconds(200); o.BatchMaxEvents = 1; });
        sink = new LokiSink(options, sender, TimeProvider.System, metrics);
        sink.Emit(TestEvents.WithApp("in flight"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 4; i++) sink.Emit(TestEvents.WithApp("queued" + i, i));

        sink.Dispose();

        Assert.Equal(5, capture.Total("lari.logs.loki.dropped:shutdown"));
    }

    [Fact]
    public async Task Recursion_EventsLoggedWhilePushingAreIgnored()
    {
        LokiSink? sink = null;
        var sender = new ScriptedSender((_, _, _) =>
        {
            sink!.Emit(TestEvents.WithApp("emitted from inside the push"));
            return Task.FromResult(new PushResult(PushOutcome.Success, 204));
        });
        using var harness = Harness.Create(sender: sender);
        sink = harness.Sink;

        sink.Emit(TestEvents.WithApp("outer"));
        await sink.FlushAsync();
        await sink.FlushAsync();

        Assert.Equal(1, harness.Capture.Total("lari.logs.loki.dropped:recursion"));
        Assert.Equal(1, sender.Calls);
        Assert.Equal(["outer"], sender.Bodies.SelectMany(PushPayload.Messages));
    }

    [Fact]
    public async Task Recursion_EventsFromTheSinkNamespaceAreIgnored()
    {
        using var harness = Harness.Create();

        harness.Sink.Emit(TestEvents.Make(
            "own event",
            properties: [("SourceContext", "Lari.AI.Observability.Logging.Sinks.Loki.LokiSink")]));
        harness.Sink.Emit(TestEvents.WithApp("normal"));
        await harness.Sink.FlushAsync();

        Assert.Equal(1, harness.Capture.Total("lari.logs.loki.dropped:recursion"));
        Assert.Equal(["normal"], harness.Sender.Bodies.SelectMany(PushPayload.Messages));
    }

    [Fact]
    public void Diagnostics_AreRateLimitedPerCategory()
    {
        var inner = new RecordingDiagnostics();
        var time = new ManualTimeProvider();
        var limited = new RateLimitedDiagnostics(inner, time);

        for (var i = 0; i < 5; i++) limited.Warn("rejected", "first window " + i);
        limited.Warn("unavailable", "other category");
        time.Advance(TimeSpan.FromSeconds(59));
        limited.Warn("rejected", "still limited");
        time.Advance(TimeSpan.FromSeconds(2));
        limited.Warn("rejected", "second window");

        Assert.Equal(["first window 0", "other category", "second window"], inner.Messages.Select(m => m.Message));
    }

    [Fact]
    public async Task QueueDepthGauge_ReportsTheQueuedEvents()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new ScriptedSender(async (_, _, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return new PushResult(PushOutcome.Success, 204);
        });
        using var harness = Harness.Create(o => o.BatchMaxEvents = 1, sender);
        harness.Sink.Emit(TestEvents.WithApp("in flight"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 4; i++) harness.Sink.Emit(TestEvents.WithApp("q" + i, i));

        try
        {
            harness.Capture.Observe();

            Assert.Equal(4, harness.Capture.Total("lari.logs.loki.queue_depth"));
        }
        finally
        {
            release.SetResult();
        }
    }

    [Theory]
    [InlineData("Logging:Loki:Auth:Scheme", "Digest")]
    [InlineData("Logging:Loki:Compression", "brotli")]
    [InlineData("Logging:Loki:Retry:MaxAttempts", "0")]
    [InlineData("Logging:Loki:Retry:MaxAttempts", "99")]
    [InlineData("Logging:Loki:Retry:InitialDelay", "0s")]
    [InlineData("Logging:Loki:Retry:MaxDelay", "-1s")]
    public void InvalidReliabilityOptions_FailFastNamingTheKey(string key, string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => LokiSinkOptions.FromConfiguration(OptionsTests.Config((key, value))));

        Assert.Contains(key, ex.Message);
    }

    [Fact]
    public void InitialDelayAboveMaxDelay_IsRejected()
    {
        Assert.Throws<InvalidOperationException>(() => LokiSinkOptions.FromConfiguration(OptionsTests.Config(
            ("Logging:Loki:Retry:InitialDelay", "1m"),
            ("Logging:Loki:Retry:MaxDelay", "10s"))));
    }

    [Fact]
    public void AuthSchemeWithoutASecretName_IsRejected()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => LokiSinkOptions.FromConfiguration(OptionsTests.Config(("Logging:Loki:Auth:Scheme", "Basic"))));

        Assert.Contains("Logging:Loki:Auth:SecretName", ex.Message);
    }

    [Theory]
    [InlineData("user:password with spaces")]
    [InlineData("tok=abc==")]
    [InlineData("a,b")]
    public void SecretName_ThatLooksLikeAValueIsRejectedWithoutEchoingIt(string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => LokiSinkOptions.FromConfiguration(OptionsTests.Config(
            ("Logging:Loki:Auth:Scheme", "Bearer"),
            ("Logging:Loki:Auth:SecretName", value))));

        Assert.Contains("Logging:Loki:Auth:SecretName", ex.Message);
        Assert.DoesNotContain(value, ex.Message);
    }

    [Fact]
    public void ReliabilityOptions_BindFromConfiguration()
    {
        var options = LokiSinkOptions.FromConfiguration(OptionsTests.Config(
            ("Logging:Loki:Compression", "none"),
            ("Logging:Loki:Retry:MaxAttempts", "3"),
            ("Logging:Loki:Retry:InitialDelay", "250ms"),
            ("Logging:Loki:Retry:MaxDelay", "10s"),
            ("Logging:Loki:Auth:Scheme", "bearer"),
            ("Logging:Loki:Auth:SecretName", "LOKI_TOKEN"),
            ("Logging:Loki:Tls:CaSecretName", "LOKI_CA")));

        Assert.Equal(LokiCompression.None, options.Compression);
        Assert.Equal(3, options.RetryMaxAttempts);
        Assert.Equal(TimeSpan.FromMilliseconds(250), options.RetryInitialDelay);
        Assert.Equal(TimeSpan.FromSeconds(10), options.RetryMaxDelay);
        Assert.Equal(LokiAuthScheme.Bearer, options.AuthScheme);
        Assert.Equal("LOKI_TOKEN", options.AuthSecretName);
        Assert.Equal("LOKI_CA", options.TlsCaSecretName);
    }

    [Fact]
    public void MissingCaSecret_DisablesTheSinkWithOneWarning()
    {
        var diagnostics = new RecordingDiagnostics();
        var options = Options(o => o.TlsCaSecretName = "LOKI_CA");

        var sink = LokiSink.TryCreate(options, new LokiSinkDependencies { Secrets = new DictionarySecrets([]), Diagnostics = diagnostics });

        Assert.Null(sink);
        Assert.Contains("Logging:Loki:Tls:CaSecretName", Assert.Single(diagnostics.Messages).Message);
    }

    [Fact]
    public void InvalidCaBundle_DisablesTheSinkWithoutEchoingTheValue()
    {
        var diagnostics = new RecordingDiagnostics();
        var options = Options(o => o.TlsCaSecretName = "LOKI_CA");

        var sink = LokiSink.TryCreate(options, new LokiSinkDependencies
        {
            Secrets = new DictionarySecrets(new() { ["LOKI_CA"] = "not a pem bundle" }),
            Diagnostics = diagnostics,
        });

        Assert.Null(sink);
        Assert.DoesNotContain("not a pem bundle", Assert.Single(diagnostics.Messages).Message);
    }

    [Fact]
    public void ValidCaBundle_StartsTheSink()
    {
        using var ca = CreateCa("CN=Lari Test CA");
        var pem = ca.ExportCertificatePem();

        using var sink = LokiSink.TryCreate(
            Options(o => o.TlsCaSecretName = "LOKI_CA"),
            new LokiSinkDependencies { Secrets = new DictionarySecrets(new() { ["LOKI_CA"] = pem }) });

        Assert.NotNull(sink);
    }

    [Fact]
    public void Tls_AcceptsACertificateIssuedByTheConfiguredCa()
    {
        using var ca = CreateCa("CN=Lari Test CA");
        using var leaf = CreateLeaf(ca, "loki.test");
        var roots = new X509Certificate2Collection(ca);

        Assert.True(LokiTls.Validate(leaf, SslPolicyErrors.RemoteCertificateChainErrors, roots));
    }

    [Fact]
    public void Tls_RefusesACertificateFromAnotherCa()
    {
        using var ca = CreateCa("CN=Lari Test CA");
        using var other = CreateCa("CN=Other CA");
        using var leaf = CreateLeaf(other, "loki.test");

        Assert.False(LokiTls.Validate(leaf, SslPolicyErrors.RemoteCertificateChainErrors, new X509Certificate2Collection(ca)));
    }

    [Fact]
    public void Tls_NeverAcceptsANameMismatchOrAMissingCertificate()
    {
        using var ca = CreateCa("CN=Lari Test CA");
        using var leaf = CreateLeaf(ca, "other-host.test");
        var roots = new X509Certificate2Collection(ca);

        Assert.False(LokiTls.Validate(
            leaf, SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors, roots));
        Assert.False(LokiTls.Validate(null, SslPolicyErrors.RemoteCertificateNotAvailable, roots));
        Assert.True(LokiTls.Validate(leaf, SslPolicyErrors.None, roots));
    }

    private static X509Certificate2 CreateCa(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        using var self = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private static X509Certificate2 CreateLeaf(X509Certificate2 issuer, string host)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        using var signed = request.Create(issuer, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), RandomNumberGenerator.GetBytes(8));
        return X509CertificateLoader.LoadCertificate(signed.Export(X509ContentType.Cert));
    }
}
