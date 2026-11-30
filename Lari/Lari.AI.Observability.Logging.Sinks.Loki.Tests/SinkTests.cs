using System.Diagnostics;
using System.Net;
using Serilog;
using Xunit;

namespace Lari.AI.Observability.Logging.Sinks.Loki.Tests;

public class SinkTests
{
    private static ScriptedSender Stalled(TaskCompletionSource started, TaskCompletionSource release) =>
        new(async (_, _, token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return new PushResult(PushOutcome.Success, 204);
        });

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Emit_PushesQueuedEventsAndCountsThemAsSent()
    {
        using var harness = Harness.Create();

        for (var i = 0; i < 3; i++) harness.Sink.Emit(TestEvents.WithApp("event " + i, i));
        await harness.Sink.FlushAsync();

        Assert.Equal(3, harness.Capture.Total("lari.logs.loki.sent"));
        Assert.Equal(["event 0", "event 1", "event 2"], harness.Sender.Bodies.SelectMany(PushPayload.Messages));
    }

    [Fact]
    public async Task Emit_NeverBlocksOrThrowsWhileTheBackendIsStalled()
    {
        var started = NewSignal();
        var release = NewSignal();
        using var harness = Harness.Create(
            o => { o.BatchMaxEvents = 1; o.QueueMaxEvents = 100; },
            Stalled(started, release));

        harness.Sink.Emit(TestEvents.WithApp("first"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 5_000; i++) harness.Sink.Emit(TestEvents.WithApp("burst " + i, i));
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), "emit must not wait for the stalled backend");
        release.SetResult();
    }

    [Fact]
    public async Task DropNewest_DropsTheOverflowAndCountsItExactly()
    {
        var started = NewSignal();
        var release = NewSignal();
        using var harness = Harness.Create(
            o => { o.BatchMaxEvents = 1; o.QueueMaxEvents = 10; },
            Stalled(started, release));

        harness.Sink.Emit(TestEvents.WithApp("in flight"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 13; i++) harness.Sink.Emit(TestEvents.WithApp("queued " + i, i));

        Assert.Equal(3, harness.Capture.Total("lari.logs.loki.dropped:queue_full"));
        Assert.Equal(10, harness.Sink.QueuedEvents);

        release.SetResult();
        await harness.Sink.FlushAsync();
        var delivered = harness.Sender.Bodies.SelectMany(PushPayload.Messages).ToList();
        Assert.Equal(11, delivered.Count);
        Assert.Contains("queued 9", delivered);
        Assert.DoesNotContain("queued 10", delivered);
    }

    [Fact]
    public async Task DropOldest_KeepsTheNewestEvents()
    {
        var started = NewSignal();
        var release = NewSignal();
        using var harness = Harness.Create(
            o => { o.BatchMaxEvents = 1; o.QueueMaxEvents = 10; o.DropPolicy = LokiDropPolicy.DropOldest; },
            Stalled(started, release));

        harness.Sink.Emit(TestEvents.WithApp("in flight"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 13; i++) harness.Sink.Emit(TestEvents.WithApp("queued " + i, i));

        Assert.Equal(3, harness.Capture.Total("lari.logs.loki.dropped:queue_full"));

        release.SetResult();
        await harness.Sink.FlushAsync();
        var delivered = harness.Sender.Bodies.SelectMany(PushPayload.Messages).ToList();
        Assert.DoesNotContain("queued 0", delivered);
        Assert.DoesNotContain("queued 2", delivered);
        Assert.Contains("queued 3", delivered);
        Assert.Contains("queued 12", delivered);
    }

    [Fact]
    public async Task ByteCap_DropsWhenTheQueueIsFullOfBytes()
    {
        var started = NewSignal();
        var release = NewSignal();
        using var harness = Harness.Create(
            o =>
            {
                o.BatchMaxEvents = 1;
                o.BatchMaxBytes = 4096;
                o.QueueMaxBytes = 4096;
            },
            Stalled(started, release));

        harness.Sink.Emit(TestEvents.WithApp("in flight"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var filler = new string('z', 800);
        for (var i = 0; i < 12; i++) harness.Sink.Emit(TestEvents.WithApp(filler, i));

        Assert.True(harness.Capture.Total("lari.logs.loki.dropped:queue_full") > 0);
        Assert.True(harness.Sink.QueuedBytes <= 4096, "queued bytes stay under the cap");
        release.SetResult();
    }

    [Fact]
    public void EventLargerThanTheQueue_IsDroppedAsTooLarge()
    {
        using var harness = Harness.Create(o =>
        {
            o.QueueMaxBytes = 1024;
            o.BatchMaxBytes = 1024;
            o.MaxLineBytes = 8192;
        });

        harness.Sink.Emit(TestEvents.WithApp(new string('q', 4000)));

        Assert.Equal(1, harness.Capture.Total("lari.logs.loki.dropped:too_large"));
        Assert.Equal(0, harness.Sink.QueuedEvents);
    }

    [Fact]
    public async Task Batch_ClosesAtTheEventLimit()
    {
        using var harness = Harness.Create(o => o.BatchMaxEvents = 3);

        for (var i = 0; i < 7; i++) harness.Sink.Emit(TestEvents.WithApp("e" + i, i));
        await Wait.UntilAsync(() => harness.Sender.Calls >= 2, "two full batches");

        Assert.Equal(["e0", "e1", "e2"], PushPayload.Messages(harness.Sender.Bodies[0]));
        Assert.Equal(["e3", "e4", "e5"], PushPayload.Messages(harness.Sender.Bodies[1]));

        await Wait.TimerAsync(harness.Time);
        Assert.Equal(2, harness.Sender.Calls);
        harness.Time.Advance(harness.Options.BatchMaxWait);
        await Wait.UntilAsync(() => harness.Sender.Calls == 3, "the partial batch");
        Assert.Equal(["e6"], PushPayload.Messages(harness.Sender.Bodies[2]));
    }

    [Fact]
    public async Task Batch_ClosesAtTheByteLimit()
    {
        using var harness = Harness.Create(o =>
        {
            o.BatchMaxEvents = 100;
            o.BatchMaxBytes = 1500;
        });
        var text = new string('b', 600);

        for (var i = 0; i < 4; i++) harness.Sink.Emit(TestEvents.WithApp(text + i, i));
        await Wait.UntilAsync(() => harness.Sender.Calls >= 1, "a byte-limited batch");

        Assert.Equal(2, PushPayload.Messages(harness.Sender.Bodies[0]).Count());
    }

    [Fact]
    public async Task Batch_WaitsForTheMaxWaitBeforeSendingAPartialBatch()
    {
        using var harness = Harness.Create();

        harness.Sink.Emit(TestEvents.WithApp("lonely"));
        await Wait.TimerAsync(harness.Time);

        harness.Time.Advance(harness.Options.BatchMaxWait - TimeSpan.FromMilliseconds(1));
        await Task.Delay(50);
        Assert.Equal(0, harness.Sender.Calls);

        harness.Time.Advance(TimeSpan.FromMilliseconds(1));
        await Wait.UntilAsync(() => harness.Sender.Calls == 1, "the timed-out batch");
        Assert.Equal(["lonely"], PushPayload.Messages(harness.Sender.Bodies[0]));
    }

    [Fact]
    public async Task Dispose_FlushesQueuedEventsBeforeReturning()
    {
        var harness = Harness.Create();
        for (var i = 0; i < 5; i++) harness.Sink.Emit(TestEvents.WithApp("e" + i, i));

        harness.Sink.Dispose();

        Assert.Equal(5, harness.Sender.Bodies.SelectMany(PushPayload.Messages).Count());
        Assert.Equal(5, harness.Capture.Total("lari.logs.loki.sent"));
        harness.Capture.Dispose();
        await Task.CompletedTask;
    }

    [Fact]
    public void EmitAfterDispose_IsDroppedWithoutThrowing()
    {
        var harness = Harness.Create();
        harness.Sink.Dispose();

        harness.Sink.Emit(TestEvents.WithApp("late"));

        Assert.Equal(1, harness.Capture.Total("lari.logs.loki.dropped:shutdown"));
    }

    [Fact]
    public async Task Rejected4xx_IsDroppedAndCounted()
    {
        var sender = new ScriptedSender((_, _, _) => Task.FromResult(new PushResult(PushOutcome.Rejected, 400)));
        using var harness = Harness.Create(sender: sender);

        harness.Sink.Emit(TestEvents.WithApp("x"));
        await harness.Sink.FlushAsync();

        Assert.Equal(1, harness.Capture.Total("lari.logs.loki.dropped:rejected"));
        Assert.Equal(0, harness.Capture.Total("lari.logs.loki.sent"));
    }

    [Fact]
    public async Task SenderThatThrows_NeverReachesTheCaller()
    {
        var sender = new ScriptedSender((_, _, _) => throw new InvalidOperationException("boom"));
        using var harness = Harness.Create(sender: sender);

        harness.Sink.Emit(TestEvents.WithApp("x"));
        await harness.Sink.FlushAsync();
        harness.Sink.Emit(TestEvents.WithApp("y"));
        await harness.Sink.FlushAsync();

        Assert.Equal(2, harness.Capture.Total("lari.logs.loki.dropped:rejected"));
    }

    [Fact]
    public async Task Http_PostsJsonToThePushPathWithTheTenantHeader()
    {
        var handler = new RecordingHandler();
        var options = Harness.DefaultOptions();
        options.TenantId = "home-cluster";
        using var sink = new LokiSink(options, new LokiSinkDependencies { Handler = handler });

        sink.Emit(TestEvents.WithApp("hello"));
        await sink.FlushAsync();

        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("http://loki:3100/loki/api/v1/push", request.RequestUri!.ToString());
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("home-cluster", Assert.Single(request.Headers.GetValues("X-Scope-OrgID")));
        Assert.Equal(["hello"], PushPayload.Messages(body));
    }

    [Fact]
    public async Task Http_OmitsTheTenantHeaderByDefault()
    {
        var handler = new RecordingHandler();
        using var sink = new LokiSink(Harness.DefaultOptions(), new LokiSinkDependencies { Handler = handler });

        sink.Emit(TestEvents.WithApp("hello"));
        await sink.FlushAsync();

        Assert.False(Assert.Single(handler.Requests).Request.Headers.Contains("X-Scope-OrgID"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, "Success")]
    [InlineData(HttpStatusCode.OK, "Success")]
    [InlineData(HttpStatusCode.TooManyRequests, "Retryable")]
    [InlineData(HttpStatusCode.InternalServerError, "Retryable")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Retryable")]
    [InlineData(HttpStatusCode.BadRequest, "Rejected")]
    [InlineData(HttpStatusCode.Unauthorized, "Rejected")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "Rejected")]
    public void Http_ClassifiesStatusCodes(HttpStatusCode status, string expected)
    {
        using var response = new HttpResponseMessage(status);

        Assert.Equal(expected, LokiHttpSender.Classify(response).Outcome.ToString());
    }

    [Fact]
    public async Task Http_TransportFailureIsRetryableNotAnException()
    {
        var handler = new RecordingHandler((_, _) => throw new HttpRequestException("no route"));
        using var client = new HttpClient(handler);
        var sender = new LokiHttpSender(client, Harness.DefaultOptions());

        var result = await sender.SendAsync([1], CancellationToken.None);

        Assert.Equal(PushOutcome.Retryable, result.Outcome);
    }

    [Fact]
    public async Task Http_TimeoutIsRetryable()
    {
        var handler = new HangingHandler();
        var options = Harness.DefaultOptions();
        options.RequestTimeout = TimeSpan.FromMilliseconds(20);
        using var client = new HttpClient(handler);
        var sender = new LokiHttpSender(client, options);

        var result = await sender.SendAsync([1], CancellationToken.None);

        Assert.Equal(PushOutcome.Retryable, result.Outcome);
    }

    [Fact]
    public void AddLokiSink_WithoutUrlAddsNothingAndMakesNoRequests()
    {
        var configuration = OptionsTests.Config();
        var loggerConfiguration = new LoggerConfiguration();

        loggerConfiguration.AddLokiSink(configuration);
        using var logger = loggerConfiguration.CreateLogger();

        logger.Information("console only");
    }

    [Fact]
    public void AddLokiSink_WithEnabledFalseAddsNothing()
    {
        var configuration = OptionsTests.Config(("Logging:Loki:Url", "http://loki:3100"), ("Logging:Loki:Enabled", "false"));

        new LoggerConfiguration().AddLokiSink(configuration);
    }
}
