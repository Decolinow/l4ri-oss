using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.Fal.Media;
using Lari.AI.Testing.Http;
using Lari.AI.Core.Generation.Download;
using Xunit;
using static Lari.AI.Providers.Fal.Tests.FalTestSupport;

namespace Lari.AI.Providers.Fal.Tests;

public sealed class FalKlingImageToVideoClientTests
{
    private static VideoImageGenerationRequest Request(
        string prompt = "A slow push-in", int duration = 5, string? imageUri = SignedImage)
        => new(prompt, [], "image/png", duration, null, imageUri);

    private static JsonElement Body(FakeHttpMessageHandler handler)
        => JsonDocument.Parse(handler.Requests[0].Body).RootElement.Clone();

    private static GenerationJobHandle StoredHandle() => new(
        "req-123",
        "fal",
        "fal-ai/kling-video/v2.6/pro/image-to-video",
        new Dictionary<string, string>
        {
            ["statusUrl"] = "https://queue.fal.run" + StatusPath,
            ["responseUrl"] = "https://queue.fal.run" + ResultPath,
            ["cancelUrl"] = "https://queue.fal.run" + CancelPath,
            ["durationSeconds"] = "5"
        });

    [Fact]
    public async Task SubmitAsync_TakesTheNegativePromptAndAudioFlagFromTheRequestAndRefusesASeedOrFrameRate()
    {
        var handler = Handler();
        var client = Client(handler);

        await client.SubmitAsync(
            Request() with { GenerateAudio = false } with { NegativePrompt = "blur" }, null, TestContext.Current.CancellationToken);

        var body = Body(handler);
        Assert.Equal("blur", body.GetProperty("negative_prompt").GetString());
        Assert.False(body.GetProperty("generate_audio").GetBoolean());
        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SubmitAsync(Request() with { Seed = 3 }, null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SubmitAsync(Request() with { Fps = 24 }, null, TestContext.Current.CancellationToken));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GenerateFromImageAsync_WhenTheCallerCancelsWhileWaiting_CancelsTheRenderAtFal()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var handler = new FakeHttpMessageHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Put && path == CancelPath)
            {
                return HttpResponses.Json(System.Net.HttpStatusCode.OK, """{"status":"CANCELLATION_REQUESTED"}""");
            }

            if (path == StatusPath)
            {
                cancelled.Cancel();
                return HttpResponses.Json(System.Net.HttpStatusCode.OK, FixtureFile.ReadText("status-in-progress.json"));
            }

            return HttpResponses.Json(System.Net.HttpStatusCode.OK, FixtureFile.ReadText("submit-success.json"));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(handler).GenerateFromImageAsync(Request(), cancelled.Token));

        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Put && r.Uri!.AbsolutePath == CancelPath);
    }

    [Fact]
    public async Task TheCoreCancelPortCancelsTheRender_AndEatsNoOutcome()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(System.Net.HttpStatusCode.Accepted, """{"status":"CANCELLATION_REQUESTED"}"""));
        ICancelableGenerationClient client = Client(handler);

        await client.CancelAsync(StoredHandle(), TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal(CancelPath, request.Uri!.AbsolutePath);
    }

    [Fact]
    public async Task GetResultAsync_WithNoStoredDuration_UsesTheShortestLengthAndSaysItIsAnEstimate()
    {
        var handler = Handler();
        var bare = new GenerationJobHandle("req-123", "fal", null, StoredHandle().ProviderData!
            .Where(pair => pair.Key != "durationSeconds").ToDictionary(pair => pair.Key, pair => pair.Value));

        var result = await Client(handler).GetResultAsync(bare, TestContext.Current.CancellationToken);

        Assert.Equal(5, result.Video.DurationSeconds);
        Assert.True(result.Video.DurationIsEstimated);
    }

    [Fact]
    public async Task GetResultAsync_PrefersTheLengthOfTheFileOverTheRequestedOne()
    {
        var handler = Handler();

        var result = await Client(handler).GetResultAsync(StoredHandle(), TestContext.Current.CancellationToken);

        var fromFile = Mp4Duration.TryReadSeconds(FixtureFile.ReadBytes("output.mp4"));
        Assert.Equal(fromFile is not null, !result.Video.DurationIsEstimated);
        if (!result.Video.DurationIsEstimated)
        {
            Assert.Equal(fromFile, result.Video.DurationSeconds);
        }
    }

    [Fact]
    public async Task SubmitAsync_PostsTheModelPayload()
    {
        var handler = Handler();

        await Client(handler).SubmitAsync(Request(), cancellationToken: TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(ModelPath, request.Uri!.AbsolutePath);
        Assert.Equal("Key secret", request.Header("Authorization"));
        var body = Body(handler);
        Assert.Equal("A slow push-in", body.GetProperty("prompt").GetString());
        Assert.Equal(SignedImage, body.GetProperty("start_image_url").GetString());
        Assert.Equal(JsonValueKind.String, body.GetProperty("duration").ValueKind);
        Assert.Equal("5", body.GetProperty("duration").GetString());
        Assert.Equal("face drift, distorted hands, extra fingers, changed hairstyle", body.GetProperty("negative_prompt").GetString());
        Assert.False(body.GetProperty("generate_audio").GetBoolean());
        Assert.True(body.GetProperty("enable_safety_checker").GetBoolean());
    }

    [Fact]
    public async Task SubmitAsync_ReturnsAHandleWithTheUrlsFromTheResponse()
    {
        var handle = await Client(Handler()).SubmitAsync(Request(duration: 10), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("req-123", handle.ProviderRequestId);
        Assert.Equal("fal", handle.ProviderName);
        Assert.Equal("https://queue.fal.run" + StatusPath, handle.ProviderData!["statusUrl"]);
        Assert.Equal("https://queue.fal.run" + ResultPath, handle.ProviderData["responseUrl"]);
        Assert.Equal("https://queue.fal.run" + CancelPath, handle.ProviderData["cancelUrl"]);
        Assert.Equal("10", handle.ProviderData["durationSeconds"]);
    }

    [Theory]
    [InlineData("status-in-queue.json", GenerationJobState.InProgress)]
    [InlineData("status-in-progress.json", GenerationJobState.InProgress)]
    [InlineData("status-completed.json", GenerationJobState.Completed)]
    public async Task GetStatusAsync_UsesTheReturnedStatusUrl(string fixture, GenerationJobState expected)
    {
        var handler = Handler(_ => fixture);

        var status = await Client(handler).GetStatusAsync(StoredHandle(), TestContext.Current.CancellationToken);

        Assert.Equal(expected, status.State);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://queue.fal.run" + StatusPath, request.Uri!.ToString());
        Assert.Equal("Key secret", request.Header("Authorization"));
    }

    [Fact]
    public async Task GetResultAsync_FetchesTheResponseUrlThenDownloadsTheVideo()
    {
        var handler = Handler();

        var result = await Client(handler).GetResultAsync(StoredHandle(), TestContext.Current.CancellationToken);

        Assert.Equal(FixtureFile.ReadBytes("output.mp4"), result.Video.Content);
        Assert.Equal("video/mp4", result.Video.ContentType);
        Assert.Equal(5, result.Video.DurationSeconds);
        Assert.Equal("fal", result.ProviderName);
        var download = handler.Requests[^1];
        Assert.Equal("v3.fal.media", download.Uri!.Host);
        Assert.Null(download.Header("Authorization"));
        Assert.Contains(handler.Requests, r => r.Uri!.AbsolutePath == ResultPath);
    }

    [Fact]
    public async Task GetResultAsync_ReportsTheTypeOfTheValidatedFile_NotTheOneTheResponseClaims()
    {
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.AbsolutePath switch
        {
            StatusPath => HttpResponses.Json(System.Net.HttpStatusCode.OK, FixtureFile.ReadText("status-completed.json")),
            ResultPath => HttpResponses.Json(
                System.Net.HttpStatusCode.OK,
                """{"video":{"url":"https://v3.fal.media/files/example/output.mp4","content_type":"text/html"}}"""),
            _ => HttpResponses.Bytes(FixtureFile.ReadBytes("output.mp4"), "text/html")
        });

        var result = await Client(handler).GetResultAsync(StoredHandle(), TestContext.Current.CancellationToken);

        Assert.Equal("video/mp4", result.Video.ContentType);
    }

    [Fact]
    public async Task GetResultAsync_OfAJobThatIsNotCompleted_Throws()
    {
        var handler = Handler(_ => "status-in-progress.json");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Client(handler).GetResultAsync(StoredHandle(), TestContext.Current.CancellationToken));
        Assert.DoesNotContain(handler.Requests, r => r.Uri!.AbsolutePath == ResultPath);
    }

    [Fact]
    public async Task ARenderSubmittedBeforeARestartIsFetchedByHandle()
    {
        var stored = await Client(Handler()).SubmitAsync(Request(), cancellationToken: TestContext.Current.CancellationToken);
        var restored = JsonSerializer.Deserialize<GenerationJobHandle>(JsonSerializer.Serialize(stored))!;

        var otherHandler = Handler();
        var other = Client(otherHandler);
        var status = await other.GetStatusAsync(restored, TestContext.Current.CancellationToken);
        var result = await other.GetResultAsync(restored, TestContext.Current.CancellationToken);

        Assert.Equal(GenerationJobState.Completed, status.State);
        Assert.Equal(FixtureFile.ReadBytes("output.mp4"), result.Video.Content);
        Assert.DoesNotContain(otherHandler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task GenerateFromImageAsync_SubmitsPollsAndDownloads()
    {
        var handler = Handler(call => call switch
        {
            0 => "status-in-queue.json",
            1 => "status-in-progress.json",
            _ => "status-completed.json"
        });

        var result = await ((IImageToVideoGenerationClient)Client(handler))
            .GenerateFromImageAsync(Request(), TestContext.Current.CancellationToken);

        Assert.Equal(FixtureFile.ReadBytes("output.mp4"), result.Video.Content);
        // Three polls, plus one status check inside GetResultAsync.
        Assert.Equal(4, handler.Requests.Count(r => r.Uri!.AbsolutePath == StatusPath));
    }

    [Fact]
    public async Task GenerateAsync_IsNotSupported()
    {
        var client = (IVideoGenerationClient)Client(Handler());

        var exception = await Assert.ThrowsAsync<NotSupportedException>(
            () => client.GenerateAsync(new VideoGenerationRequest("a prompt", [], 5), TestContext.Current.CancellationToken));
        Assert.Equal("fal-media supports image-to-video only.", exception.Message);
    }

    [Fact]
    public async Task ABlankPromptIsRefusedBeforeAnyRequest()
        => await AssertRefused(Request(prompt: "  "));

    [Fact]
    public async Task APromptOver2500CharactersIsRefusedBeforeAnyRequest()
        => await AssertRefused(Request(prompt: new string('a', 2501)));

    [Theory]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(15)]
    public async Task ADurationOtherThanFiveOrTenIsRefusedBeforeAnyRequest(int duration)
        => await AssertRefused(Request(duration: duration));

    [Fact]
    public async Task ADurationOverTheConfiguredMaximumIsRefusedBeforeAnyRequest()
    {
        var handler = Handler();
        var client = Client(handler, Options(o => o.MaxDurationSeconds = 5));

        await Assert.ThrowsAsync<ArgumentException>(
            () => client.SubmitAsync(Request(duration: 10), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/start.png")]
    [InlineData("http://storage.example.test/start.png")]
    public async Task AMissingOrNonHttpsImageUriIsRefusedBeforeAnyRequest(string? imageUri)
    {
        var handler = Handler();
        var request = new VideoImageGenerationRequest("A slow push-in", [1, 2, 3], "image/png", 5, null, imageUri);

        var exception = await Assert.ThrowsAsync<ArgumentException>(
            () => Client(handler).SubmitAsync(request, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("signed", exception.Message);
        Assert.Empty(handler.Requests);
    }

    private static async Task AssertRefused(VideoImageGenerationRequest request)
    {
        var handler = Handler();
        await Assert.ThrowsAsync<ArgumentException>(
            () => Client(handler).SubmitAsync(request, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }
}
