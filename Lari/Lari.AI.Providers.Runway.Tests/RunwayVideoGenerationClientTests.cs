using System.Net;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Providers.Runway.Configuration;
using Lari.AI.Providers.Runway.Video;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Runway.Tests;

public sealed class RunwayVideoGenerationClientTests
{
    [Fact]
    public async Task GenerateAsync_creates_polls_and_downloads_ephemeral_output()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls switch
            {
                1 => HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-1"}"""),
                2 => HttpResponses.Json(HttpStatusCode.OK, """{"status":"SUCCEEDED","output":["https://cdn.test/video.mp4"]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Mp4())
                }
            };
        });
        var client = new RunwayVideoGenerationClient(
            new RunwayOptions
            {
                ApiKey = "secret",
                BaseUrl = "https://runway.test",
                PollIntervalSeconds = 1,
                MaxPollAttempts = 2,
                DownloadHostAllowlist = ["cdn.test"]
            },
            new HttpClient(handler));

        var result = await client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"),
            TestContext.Current.CancellationToken);

        Assert.Equal("runway", result.ProviderName);
        Assert.Equal(Mp4(), result.Video.Content);
        Assert.Equal(5, result.Video.DurationSeconds);
        Assert.True(result.Video.DurationIsEstimated);
        Assert.Equal(3, calls);
        Assert.Contains("720:1280", handler.Requests[0].Body);
        Assert.Equal("Bearer", handler.Requests[0].Header("Authorization")?.Split(' ')[0]);
        Assert.Equal("2024-11-06", handler.Requests[0].Header("X-Runway-Version"));
    }

    [Fact]
    public async Task GenerateAsync_DownloadsFromAllowlistedHostWithoutAuthorizationHeader()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls switch
            {
                1 => HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-1"}"""),
                2 => HttpResponses.Json(HttpStatusCode.OK, """{"status":"SUCCEEDED","output":["https://cdn.test/video.mp4"]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Mp4())
                }
            };
        });
        var client = new RunwayVideoGenerationClient(
            Options(allowlist: ["cdn.test"]),
            new HttpClient(handler));

        await client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"),
            TestContext.Current.CancellationToken);

        // Index 0 is task creation and index 1 is polling; both target the Runway API and carry the key.
        Assert.Equal("https://cdn.test/video.mp4", handler.Requests[2].Uri?.ToString());
        Assert.Null(handler.Requests[2].Header("Authorization")?.Split(' ')[0]);
        Assert.Null(handler.Requests[2].Header("X-Runway-Version"));
    }

    [Fact]
    public async Task GenerateAsync_WhenOutputUrlIsOnUnlistedHost_RefusesWithoutSendingCredentials()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls switch
            {
                1 => HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-1"}"""),
                2 => HttpResponses.Json(HttpStatusCode.OK, """{"status":"SUCCEEDED","output":["https://attacker.test/steal.mp4"]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Mp4())
                }
            };
        });
        var client = new RunwayVideoGenerationClient(
            Options(allowlist: ["cdn.test"]),
            new HttpClient(handler));

        await Assert.ThrowsAsync<InvalidDataException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"),
            TestContext.Current.CancellationToken));

        Assert.DoesNotContain(handler.Requests, request => request.Uri?.Host == "attacker.test");
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task GenerateAsync_WhenDownloadExceedsMaxBytesWithoutContentLength_RefusesBody()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls switch
            {
                1 => HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-1"}"""),
                2 => HttpResponses.Json(HttpStatusCode.OK, """{"status":"SUCCEEDED","output":["https://cdn.test/video.mp4"]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    // StreamContent does not declare a length, so only the streamed byte count can enforce the limit.
                    Content = new StreamContent(new MemoryStream(new byte[64]))
                }
            };
        });
        var client = new RunwayVideoGenerationClient(
            Options(allowlist: ["cdn.test"], maxDownloadBytes: 16),
            new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"),
            TestContext.Current.CancellationToken));

        Assert.Contains("maximum download size", exception.Message);
    }

    [Fact]
    public async Task GenerateAsync_WhenDeclaredContentLengthExceedsMaxBytes_RefusesBeforeReadingBody()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls switch
            {
                1 => HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-1"}"""),
                2 => HttpResponses.Json(HttpStatusCode.OK, """{"status":"SUCCEEDED","output":["https://cdn.test/video.mp4"]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[64])
                }
            };
        });
        var client = new RunwayVideoGenerationClient(
            Options(allowlist: ["cdn.test"], maxDownloadBytes: 16),
            new HttpClient(handler));

        await Assert.ThrowsAsync<InvalidDataException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task GenerateFromImageAsync_sends_materialized_data_uri()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls switch
            {
                1 => HttpResponses.Json(HttpStatusCode.OK, """{"id":"image-task"}"""),
                2 => HttpResponses.Json(HttpStatusCode.OK, """{"status":"SUCCEEDED","output":["https://cdn.test/image-video.mp4"]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Mp4())
                }
            };
        });
        var client = new RunwayVideoGenerationClient(
            Options(allowlist: ["cdn.test"]),
            new HttpClient(handler));

        var imageToVideo = (IImageToVideoGenerationClient)client;
        var result = await imageToVideo.GenerateFromImageAsync(
            new VideoImageGenerationRequest(
                "make the logo animate", [137, 80, 78, 71], "image/png", 4, "16:9"),
            TestContext.Current.CancellationToken);

        using var request = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal(Mp4(), result.Video.Content);
        Assert.Equal("data:image/png;base64,iVBORw==", request.RootElement.GetProperty("promptImage").GetString());
        Assert.Equal("1280:720", request.RootElement.GetProperty("ratio").GetString());
    }

    [Fact]
    public async Task GenerateAsync_WhenTheTenantTimeoutElapses_Throws()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                Thread.Sleep(3000);
                return HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-1"}""");
            }

            return HttpResponses.Json(HttpStatusCode.OK, """{"status":"RUNNING"}""");
        });
        var options = Options(allowlist: ["cdn.test"]);
        options.TimeoutSeconds = 1;
        var client = new RunwayVideoGenerationClient(options, new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<RunwayTimeoutException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"),
            TestContext.Current.CancellationToken));

        // The create answer arrived late but arrived: the task exists and the handle names it.
        Assert.Equal("task-1", exception.Handle!.ProviderRequestId);
    }

    [Fact]
    public async Task GenerateAsync_WhenTheDeadlineElapsesWhilePolling_ThrowsATimeoutWithTheHandleOfThePaidTask()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            if (calls++ == 0)
            {
                return HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-9"}""");
            }

            Thread.Sleep(1500);
            return HttpResponses.Json(HttpStatusCode.OK, """{"status":"RUNNING"}""");
        });
        var options = Options(allowlist: ["cdn.test"]);
        options.TimeoutSeconds = 1;
        options.MaxPollAttempts = 100;
        var client = new RunwayVideoGenerationClient(options, new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<RunwayTimeoutException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"), TestContext.Current.CancellationToken));

        Assert.Equal("task-9", exception.Handle!.ProviderRequestId);
        Assert.Equal("runway", exception.Handle.ProviderName);
    }

    [Fact]
    public async Task GenerateAsync_WhenOnlyTheDownloadRunsOutOfTime_ThrowsATimeoutWithTheHandleAndTheCallDeadlineIsNotUsed()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            if (calls == 1)
            {
                return HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-5"}""");
            }

            if (calls == 2)
            {
                return HttpResponses.Json(HttpStatusCode.OK, """{"status":"SUCCEEDED","output":["https://cdn.test/video.mp4"]}""");
            }

            Thread.Sleep(2500);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Mp4()) };
        });
        var options = Options(allowlist: ["cdn.test"]);
        options.TimeoutSeconds = 900;
        options.DownloadTimeoutSeconds = 1;
        var client = new RunwayVideoGenerationClient(options, new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<RunwayTimeoutException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"), TestContext.Current.CancellationToken));

        Assert.Equal("task-5", exception.Handle!.ProviderRequestId);
        Assert.Contains("download", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetResultAsync_WhenOnlyTheDownloadRunsOutOfTime_ThrowsATimeoutWithTheHandle()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            if (calls++ == 0)
            {
                return HttpResponses.Json(HttpStatusCode.OK, """{"status":"SUCCEEDED","output":["https://cdn.test/video.mp4"]}""");
            }

            Thread.Sleep(2500);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Mp4()) };
        });
        var options = Options(allowlist: ["cdn.test"]);
        options.DownloadTimeoutSeconds = 1;
        var client = new RunwayVideoGenerationClient(options, new HttpClient(handler));
        var handle = new GenerationJobHandle("task-6", "runway", options.Model);

        var exception = await Assert.ThrowsAsync<RunwayTimeoutException>(() => client.GetResultAsync(handle, TestContext.Current.CancellationToken));

        Assert.Equal("task-6", exception.Handle!.ProviderRequestId);
    }

    [Fact]
    public async Task GenerateAsync_WhenTheCallerCancels_StillThrowsACancellation()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await cancelled.CancelAsync();
        var client = new RunwayVideoGenerationClient(
            Options(allowlist: ["cdn.test"]), new HttpClient(new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """{"id":"t"}"""))));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"), cancelled.Token));
    }

    [Fact]
    public async Task GenerateAsync_WhenTheCallerCancelsAfterTheTaskExists_CancelsTheTaskAtRunway()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (request.Method == HttpMethod.Post)
            {
                return HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-5"}""");
            }

            cancelled.Cancel();
            return HttpResponses.Json(HttpStatusCode.OK, """{"status":"RUNNING"}""");
        });
        var client = new RunwayVideoGenerationClient(Options(allowlist: ["cdn.test"]), new HttpClient(handler));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"), cancelled.Token));

        var delete = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Delete);
        Assert.EndsWith("/v1/tasks/task-5", delete.Uri!.AbsolutePath);
    }

    [Fact]
    public async Task GenerateAsync_WhenTheDeadlinePassesNotTheCaller_DoesNotCancelTheTask()
    {
        var handler = new FakeHttpMessageHandler(request => request.Method == HttpMethod.Post
            ? HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-6"}""")
            : HttpResponses.Json(HttpStatusCode.OK, """{"status":"RUNNING"}"""));
        var options = Options(allowlist: ["cdn.test"]);
        options.MaxPollAttempts = 1;
        var client = new RunwayVideoGenerationClient(options, new HttpClient(handler));

        await Assert.ThrowsAsync<RunwayTimeoutException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"), TestContext.Current.CancellationToken));

        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task CancelAsync_DeletesTheTask_AndAMissingTaskIsNotAnError()
    {
        var status = HttpStatusCode.NoContent;
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(status));
        ICancelableGenerationClient client = new RunwayVideoGenerationClient(Options(), new HttpClient(handler));
        var handle = new GenerationJobHandle("task-1", "runway", "gen4_turbo", null);

        await client.CancelAsync(handle, TestContext.Current.CancellationToken);
        status = HttpStatusCode.NotFound;
        await client.CancelAsync(handle, TestContext.Current.CancellationToken);
        status = HttpStatusCode.InternalServerError;
        await Assert.ThrowsAsync<HttpRequestException>(() => client.CancelAsync(handle, TestContext.Current.CancellationToken));

        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Delete, r.Method));
    }

    [Fact]
    public async Task GenerateAsync_SurvivesATransientErrorBetweenStatusChecks()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(request =>
        {
            calls++;
            return request.RequestUri!.Host == "cdn.test"
                ? HttpResponses.Bytes(Mp4(), "video/mp4")
                : calls switch
                {
                    1 => HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-1"}"""),
                    2 => HttpResponses.Json(HttpStatusCode.OK, """{"status":"RUNNING"}"""),
                    3 => HttpResponses.Status(HttpStatusCode.ServiceUnavailable),
                    _ => HttpResponses.Json(HttpStatusCode.OK, """{"status":"SUCCEEDED","output":["https://cdn.test/video.mp4"]}""")
                };
        });
        var options = Options(allowlist: ["cdn.test"]);
        options.MaxPollAttempts = 6;
        var client = new RunwayVideoGenerationClient(options, new HttpClient(handler));

        var result = await client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"), TestContext.Current.CancellationToken);

        Assert.Equal(Mp4(), result.Video.Content);
    }

    [Fact]
    public async Task GenerateAsync_AfterRepeatedTransientErrors_ThrowsATimeoutWithTheHandle()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ => calls++ == 0
            ? HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-2"}""")
            : HttpResponses.Status(HttpStatusCode.BadGateway));
        var options = Options(allowlist: ["cdn.test"]);
        options.MaxPollAttempts = 20;
        var client = new RunwayVideoGenerationClient(options, new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<RunwayTimeoutException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"), TestContext.Current.CancellationToken));

        Assert.Equal("task-2", exception.Handle!.ProviderRequestId);
    }

    [Fact]
    public async Task GenerateAsync_AFailedTaskCarriesTheProviderFailureMessage()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ => calls++ == 0
            ? HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-3"}""")
            : HttpResponses.Json(HttpStatusCode.OK, """{"status":"FAILED","failure":"content moderation"}"""));
        var client = new RunwayVideoGenerationClient(Options(allowlist: ["cdn.test"]), new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"), TestContext.Current.CancellationToken));

        Assert.Contains("content moderation", exception.Message);
    }

    [Fact]
    public async Task ARenderSubmittedBeforeARestartIsFetchedByHandleWithoutASecondSubmission()
    {
        var handlerA = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-1"}"""));
        var clientA = new RunwayVideoGenerationClient(Options(allowlist: ["cdn.test"]), new HttpClient(handlerA));
        var submitter = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)clientA;

        var handle = await submitter.SubmitAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, "9:16"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("task-1", handle.ProviderRequestId);
        Assert.Equal("runway", handle.ProviderName);

        // A new client instance with its own handler stands for a restarted process.
        var handlerB = new FakeHttpMessageHandler(request => request.RequestUri!.Host == "cdn.test"
            ? HttpResponses.Bytes(Mp4(), "video/mp4")
            : HttpResponses.Json(
                HttpStatusCode.OK, """{"status":"SUCCEEDED","output":["https://cdn.test/video.mp4"]}"""));
        var clientB = new RunwayVideoGenerationClient(Options(allowlist: ["cdn.test"]), new HttpClient(handlerB));
        var fetcher = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)clientB;

        var status = await fetcher.GetStatusAsync(handle, TestContext.Current.CancellationToken);
        var result = await fetcher.GetResultAsync(handle, TestContext.Current.CancellationToken);

        Assert.Equal(GenerationJobState.Completed, status.State);
        Assert.Equal(Mp4(), result.Video.Content);
        Assert.Equal(5, result.Video.DurationSeconds);
        Assert.Equal("task-1", result.Video.ProviderRequestId);
        Assert.DoesNotContain(handlerB.Requests, request => request.Method == HttpMethod.Post);
        Assert.Null(handlerB.Requests[^1].Header("Authorization"));
    }

    [Theory]
    [InlineData("FAILED")]
    [InlineData("CANCELED")]
    public async Task GetStatusAsync_MapsFailedAndCanceledToFailed(string taskStatus)
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, $$"""{"status":"{{taskStatus}}"}"""));
        var client = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)
            new RunwayVideoGenerationClient(Options(), new HttpClient(handler));

        var status = await client.GetStatusAsync(
            new GenerationJobHandle("task-1", "runway"), TestContext.Current.CancellationToken);

        Assert.Equal(GenerationJobState.Failed, status.State);
        Assert.Equal(taskStatus, status.FailureCode);
    }

    [Fact]
    public async Task GetStatusAsync_MapsRunningToInProgress()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """{"status":"RUNNING"}"""));
        var client = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)
            new RunwayVideoGenerationClient(Options(), new HttpClient(handler));

        var status = await client.GetStatusAsync(
            new GenerationJobHandle("task-1", "runway"), TestContext.Current.CancellationToken);

        Assert.Equal(GenerationJobState.InProgress, status.State);
    }

    [Fact]
    public async Task GetResultAsync_WhenNotCompleted_Throws()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """{"status":"RUNNING"}"""));
        var client = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)
            new RunwayVideoGenerationClient(Options(), new HttpClient(handler));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResultAsync(
            new GenerationJobHandle("task-1", "runway"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SubmitAsync_FromAnImage_UsesTheImageToVideoEndpoint()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-2"}"""));
        var client = (IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult>)
            new RunwayVideoGenerationClient(Options(), new HttpClient(handler));

        var handle = await client.SubmitAsync(
            new VideoImageGenerationRequest("animate", [137, 80], "image/png", 4, "16:9"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("task-2", handle.ProviderRequestId);
        Assert.Equal("/v1/image_to_video", handler.Requests[0].Uri!.AbsolutePath);
    }

    [Fact]
    public void TheFactory_LetsATenantOnlyNarrowTheOperatorDownloadHosts()
    {
        var host = Microsoft.Extensions.Options.Options.Create(new RunwayOptions { DownloadHostAllowlist = ["cdn.operator.test"] });
        var factory = new Lari.AI.Providers.Runway.Video.RunwayVideoGenerationClientFactory(
            new NoHttpFactory(), host);

        Assert.Empty(factory.BuildOptions(new Dictionary<string, string> { ["ApiKey"] = "k", ["DownloadHostAllowlist"] = "evil.test, 127.0.0.1" }).DownloadHostAllowlist);
        Assert.Equal(["a.cdn.operator.test"], factory.BuildOptions(new Dictionary<string, string> { ["ApiKey"] = "k", ["DownloadHostAllowlist"] = "a.cdn.operator.test, evil.test" }).DownloadHostAllowlist);
        Assert.Equal(["cdn.operator.test"], factory.BuildOptions(new Dictionary<string, string> { ["ApiKey"] = "k" }).DownloadHostAllowlist);
    }

    [Fact]
    public void TheFactory_ClampsATenantMaxDownloadBytesToTheHostCeiling()
    {
        var host = Microsoft.Extensions.Options.Options.Create(new RunwayOptions { MaxDownloadBytes = 1000 });
        var factory = new Lari.AI.Providers.Runway.Video.RunwayVideoGenerationClientFactory(new NoHttpFactory(), host);
        var tenantA = new Dictionary<string, string> { ["ApiKey"] = "k", ["MaxDownloadBytes"] = "999999999" };
        var tenantB = new Dictionary<string, string> { ["ApiKey"] = "k", ["MaxDownloadBytes"] = "400" };

        Assert.Equal(1000, factory.BuildOptions(tenantA).MaxDownloadBytes);
        Assert.Equal(400, factory.BuildOptions(tenantB).MaxDownloadBytes);
        Assert.Equal(1000, factory.BuildOptions(new Dictionary<string, string> { ["ApiKey"] = "k", ["MaxDownloadBytes"] = "-5" }).MaxDownloadBytes);
        Assert.Equal(1000, factory.BuildOptions(new Dictionary<string, string> { ["ApiKey"] = "k", ["MaxDownloadBytes"] = "abc" }).MaxDownloadBytes);
        Assert.Equal(1000, factory.BuildOptions(new Dictionary<string, string> { ["ApiKey"] = "k" }).MaxDownloadBytes);
    }

    [Fact]
    public void TheFactory_WithoutHostOptions_CapsAtTheDefaultCeiling()
    {
        var factory = new Lari.AI.Providers.Runway.Video.RunwayVideoGenerationClientFactory(new NoHttpFactory(), null);

        Assert.Equal(RunwayOptions.DefaultMaxDownloadBytes, factory.BuildOptions(new Dictionary<string, string> { ["ApiKey"] = "k", ["MaxDownloadBytes"] = "9999999999999" }).MaxDownloadBytes);
    }

    [Fact]
    public void TheDescriptor_ListsMaxDownloadBytesAndTheHostCeilingIsBoundFromConfiguration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Lari:Providers:Runway:MaxDownloadBytes"] = "2048" })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddRunwayMediaGeneration();
        using var provider = services.BuildServiceProvider();

        var descriptor = provider.GetServices<ModuleDescriptor>().Single(d => d.Name == "runway-media");
        var parameter = descriptor.Parameters.Single(p => p.Name == "MaxDownloadBytes");
        Assert.Equal("536870912", parameter.DefaultValue);
        Assert.Equal(2048, provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<RunwayOptions>>().Value.MaxDownloadBytes);
    }

    private sealed class NoHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.NotFound)));
    }

    [Fact]
    public async Task Download_RefusesContentThatIsNotAnMp4_AndANonHttpsOrIpLiteralUrl()
    {
        foreach (var (url, content) in new[]
        {
            ("https://cdn.test/video.mp4", "not a video"u8.ToArray()),
            ("http://cdn.test/video.mp4", Mp4()),
            ("https://127.0.0.1/video.mp4", Mp4())
        })
        {
            var handler = new FakeHttpMessageHandler(request => request.RequestUri!.AbsolutePath == "/v1/tasks/task-1" || request.RequestUri.Host == "runway.test"
                ? request.Method == HttpMethod.Post
                    ? HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-1"}""")
                    : HttpResponses.Json(HttpStatusCode.OK, $$"""{"status":"SUCCEEDED","output":["{{url}}"]}""")
                : HttpResponses.Bytes(content, "video/mp4"));
            var client = new RunwayVideoGenerationClient(Options(["cdn.test", "127.0.0.1"]), new HttpClient(handler));

            await Assert.ThrowsAsync<InvalidDataException>(() => client.GenerateAsync(
                new VideoGenerationRequest("a bicycle", [], 5, "9:16"), TestContext.Current.CancellationToken));
        }
    }

    /// <summary>The smallest content that passes the MP4 signature check of the shared downloader.</summary>
    [Fact]
    public async Task GenerateAsync_ReadsTheRealLengthFromTheFile()
    {
        // A movie header of 7 seconds (timescale 1000) while 5 seconds were asked for.
        var mvhd = new byte[8 + 100];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(mvhd, (uint)mvhd.Length);
        "mvhd"u8.CopyTo(mvhd.AsSpan(4));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(8 + 12), 1000);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(mvhd.AsSpan(8 + 16), 7000);
        var moov = new byte[8 + mvhd.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(moov, (uint)moov.Length);
        "moov"u8.CopyTo(moov.AsSpan(4));
        mvhd.CopyTo(moov, 8);
        byte[] ftyp = [0, 0, 0, 16, (byte)'f', (byte)'t', (byte)'y', (byte)'p', 1, 2, 3, 4, 5, 6, 7, 8];
        var file = ftyp.Concat(moov).ToArray();
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls switch
            {
                1 => HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-1"}"""),
                2 => HttpResponses.Json(HttpStatusCode.OK, """{"status":"SUCCEEDED","output":["https://cdn.test/video.mp4"]}"""),
                _ => HttpResponses.Bytes(file, "video/mp4")
            };
        });
        var client = new RunwayVideoGenerationClient(Options(allowlist: ["cdn.test"]), new HttpClient(handler));

        var result = await client.GenerateAsync(new VideoGenerationRequest("a bicycle", [], 5, "9:16"), TestContext.Current.CancellationToken);

        Assert.Equal(7, result.Video.DurationSeconds);
        Assert.False(result.Video.DurationIsEstimated);
    }

    private static byte[] Mp4() => [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', 1, 2, 3, 4, 5, 6];

    private static RunwayOptions Options(IReadOnlyList<string>? allowlist = null, long? maxDownloadBytes = null)
    {
        var options = new RunwayOptions
        {
            ApiKey = "secret",
            BaseUrl = "https://runway.test",
            PollIntervalSeconds = 1,
            MaxPollAttempts = 2
        };
        if (allowlist is not null)
        {
            options.DownloadHostAllowlist = allowlist;
        }

        if (maxDownloadBytes is not null)
        {
            options.MaxDownloadBytes = maxDownloadBytes.Value;
        }

        return options;
    }
    private static FakeHttpMessageHandler SucceedingRunwayHandler()
    {
        var calls = 0;
        return new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return calls switch
            {
                1 => HttpResponses.Json(HttpStatusCode.OK, """{"id":"task-1"}"""),
                2 => HttpResponses.Json(HttpStatusCode.OK, """{"status":"SUCCEEDED","output":["https://cdn.test/video.mp4"]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Mp4()) }
            };
        });
    }

    [Fact]
    public async Task GenerateAsync_ReportsTheDurationThatWasSent()
    {
        var handler = SucceedingRunwayHandler();
        var client = new RunwayVideoGenerationClient(Options(allowlist: ["cdn.test"]), new HttpClient(handler));

        var result = await client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 30, "9:16"), TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal(10, body.RootElement.GetProperty("duration").GetInt32());
        Assert.Equal(10, result.Video.DurationSeconds);
    }

    [Fact]
    public async Task SubmitAsync_StoresTheDurationThatWasSent()
    {
        var handler = SucceedingRunwayHandler();
        var client = new RunwayVideoGenerationClient(Options(allowlist: ["cdn.test"]), new HttpClient(handler));
        var submitter = (IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)client;

        var handle = await submitter.SubmitAsync(
            new VideoGenerationRequest("a bicycle moving", [], 1, "9:16"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("2", handle.ProviderData!["durationSeconds"]);
    }

    [Theory]
    [InlineData("1:1")]
    [InlineData("4:3")]
    public async Task GenerateAsync_WithAnUnsupportedRatio_ThrowsBeforeAnyRequest(string ratio)
    {
        var handler = SucceedingRunwayHandler();
        var client = new RunwayVideoGenerationClient(Options(allowlist: ["cdn.test"]), new HttpClient(handler));

        var exception = await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, ratio), TestContext.Current.CancellationToken));

        Assert.Contains("16:9", exception.Message);
        Assert.Contains("9:16", exception.Message);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task GenerateAsync_WithoutARatio_UsesLandscape(string? ratio)
    {
        var handler = SucceedingRunwayHandler();
        var client = new RunwayVideoGenerationClient(Options(allowlist: ["cdn.test"]), new HttpClient(handler));

        await client.GenerateAsync(
            new VideoGenerationRequest("a bicycle moving", [], 5, ratio), TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(handler.Requests[0].Body);
        Assert.Equal("1280:720", body.RootElement.GetProperty("ratio").GetString());
    }

    [Fact]
    public async Task GenerateFromImageAsync_ReportsTheClampedDurationAndRejectsAnUnsupportedRatio()
    {
        var handler = SucceedingRunwayHandler();
        var client = new RunwayVideoGenerationClient(Options(allowlist: ["cdn.test"]), new HttpClient(handler));
        var imageToVideo = (IImageToVideoGenerationClient)client;

        var result = await imageToVideo.GenerateFromImageAsync(
            new VideoImageGenerationRequest("animate", [137, 80, 78, 71], "image/png", 30, "9:16"),
            TestContext.Current.CancellationToken);
        Assert.Equal(10, result.Video.DurationSeconds);

        var rejecting = SucceedingRunwayHandler();
        var other = new RunwayVideoGenerationClient(Options(allowlist: ["cdn.test"]), new HttpClient(rejecting));
        await Assert.ThrowsAsync<ArgumentException>(() => ((IImageToVideoGenerationClient)other).GenerateFromImageAsync(
            new VideoImageGenerationRequest("animate", [137, 80, 78, 71], "image/png", 5, "1:1"),
            TestContext.Current.CancellationToken));
        Assert.Empty(rejecting.Requests);
    }
}
