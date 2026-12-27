using System.Net;
using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Media;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.GoogleGemini.Tests.GeminiTestSupport;

namespace Lari.AI.Providers.GoogleGemini.Tests;

public sealed class GeminiVideoClientTests
{
    private static readonly byte[] Face = [7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7];
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static VideoGenerationRequest TextRequest(int seconds = 8, string? aspect = "9:16", IReadOnlyList<ReferenceAsset>? references = null)
        => new("A slow push-in on a desk", references ?? [], seconds, aspect);

    private static VideoImageGenerationRequest ImageRequest(int seconds = 8)
        => new("The scene comes alive", Face, "image/png", seconds, "9:16");

    private static GeminiOptions Stored(Action<GeminiOptions>? configure = null)
        => Options(o =>
        {
            o.StoreInteractions = true;
            configure?.Invoke(o);
        });

    private static Func<HttpRequestMessage, HttpResponseMessage> Download(bool audio = true, uint duration = 8000)
        => _ => Mp4Response(audio, duration);

    [Fact]
    public async Task Sync_SendsTheDefaultsOf720p9x16AndNoStoreAndDownloadsTheFile()
    {
        var handler = Script(RespondOk("video-completed.json"), Download());
        var client = VideoClient(handler);

        var result = await client.GenerateFromImageAsync(ImageRequest(), Token);

        Assert.Equal(2, handler.Requests.Count);
        var create = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, create.Method);
        Assert.Equal($"https://{ApiHost}{InteractionsPath}", create.Uri!.ToString());
        Assert.Equal(ApiKey, create.Header("x-goog-api-key"));
        Assert.Equal("2026-05-20", create.Header("Api-Revision"));
        using var body = Body(create);
        var root = body.RootElement;
        Assert.Equal("gemini-omni-1.2-flash", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("background").GetBoolean());
        Assert.False(root.GetProperty("store").GetBoolean());
        var video = root.GetProperty("generation_config").GetProperty("video_config");
        Assert.Equal("720p", video.GetProperty("resolution").GetString());
        Assert.Equal(8, video.GetProperty("duration_seconds").GetInt32());
        Assert.Equal("9:16", video.GetProperty("aspect_ratio").GetString());
        Assert.Equal("uri", video.GetProperty("delivery").GetString());
        var input = root.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal("first_frame", input[1].GetProperty("role").GetString());
        Assert.Equal(Convert.ToBase64String(Face), input[1].GetProperty("data").GetString());

        var download = handler.Requests[1];
        Assert.Equal(HttpMethod.Get, download.Method);
        Assert.Equal(ApiKey, download.Header("x-goog-api-key"));
        Assert.Equal("video/mp4", result.Video.ContentType);
        Assert.Equal("google-gemini", result.ProviderName);
        Assert.Equal("gemini-omni-1.2-flash", result.ModelId);
        Assert.Equal("v1_vid_0001", result.Video.ProviderRequestId);
        Assert.Equal("SynthID", result.Video.Watermark);
        Assert.Null(result.Video.SourceUri);
        Assert.Equal(8, result.Video.DurationSeconds);
        Assert.Equal(new GenerationUsage(410, 46336, DurationSeconds: 8), result.Video.Usage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheResultSaysWhetherTheFileHasAnAudioTrack(bool audio)
    {
        var handler = Script(RespondOk("video-completed.json"), Download(audio));

        var result = await VideoClient(handler).GenerateAsync(TextRequest(), Token);

        Assert.Equal(audio, result.Video.HasAudioTrack);
    }

    [Fact]
    public async Task TheDurationComesFromTheFileWhenItStatesOne()
    {
        var handler = Script(RespondOk("video-completed.json"), Download(duration: 5000));

        var result = await VideoClient(handler).GenerateAsync(TextRequest(8), Token);

        Assert.Equal(5, result.Video.DurationSeconds);
        Assert.Equal(5, result.Video.Usage!.DurationSeconds);
        Assert.False(result.Video.DurationIsEstimated);
    }

    [Fact]
    public async Task TheDurationIsMarkedEstimatedWhenTheFileStatesNone()
    {
        var handler = Script(RespondOk("video-completed.json"), Download(duration: 0));

        var result = await VideoClient(handler).GenerateAsync(TextRequest(8), Token);

        Assert.Equal(8, result.Video.DurationSeconds);
        Assert.True(result.Video.DurationIsEstimated);
    }

    [Fact]
    public async Task ReferencesAreSentAsSubjectReferencesAnchorFirstAndNeverDropped()
    {
        var handler = Script(RespondOk("video-completed.json"), Download());
        var references = new[]
        {
            new ReferenceAsset("k/two", "image/jpeg", "scene", [2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2]),
            new ReferenceAsset("k/one", "image/png", "anchor", Face)
        };

        await VideoClient(handler).GenerateAsync(TextRequest(references: references), Token);

        using var body = Body(handler.Requests[0]);
        var input = body.RootElement.GetProperty("input").EnumerateArray().ToArray();
        Assert.Equal(3, input.Length);
        Assert.Equal("reference", input[1].GetProperty("role").GetString());
        Assert.Equal(Convert.ToBase64String(Face), input[1].GetProperty("data").GetString());

        var tooMany = Enumerable.Range(0, 7).Select(i => new ReferenceAsset($"k{i}", "image/png", null, Face)).ToArray();
        await Assert.ThrowsAsync<ArgumentException>(() => VideoClient(handler).GenerateAsync(TextRequest(references: tooMany), Token));
        await Assert.ThrowsAsync<ArgumentException>(() => VideoClient(handler).GenerateAsync(
            TextRequest(references: [new ReferenceAsset("k/none", "image/png", "anchor")]), Token));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(11)]
    [InlineData(16)]
    public async Task ADurationOutsideTheRangeOrAboveTheCeilingFailsBeforeTheNetwork(int seconds)
    {
        var handler = Script(RespondOk("video-completed.json"), Download());

        await Assert.ThrowsAsync<ArgumentException>(() => VideoClient(handler).GenerateAsync(TextRequest(seconds), Token));
        await Assert.ThrowsAsync<ArgumentException>(() => VideoClient(handler).GenerateFromImageAsync(ImageRequest(seconds), Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task FifteenSecondsNeedAnExplicitlyRaisedCeiling()
    {
        var handler = Script(RespondOk("video-completed.json"), Download(duration: 15000));

        var result = await VideoClient(handler, Options(o => o.MaxDurationSeconds = 15)).GenerateAsync(TextRequest(15), Token);

        Assert.Equal(15, result.Video.DurationSeconds);
        using var body = Body(handler.Requests[0]);
        Assert.Equal(15, body.RootElement.GetProperty("generation_config").GetProperty("video_config").GetProperty("duration_seconds").GetInt32());
    }

    [Fact]
    public async Task AResolutionAboveTheHostCeilingIsRefusedBeforeTheNetwork()
    {
        var handler = Script(RespondOk("video-completed.json"));

        await Assert.ThrowsAsync<ArgumentException>(
            () => VideoClient(handler, Options(o => o.VideoResolution = "1080p")).GenerateAsync(TextRequest(), Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ARaisedCeilingSendsTheHigherResolution()
    {
        var handler = Script(RespondOk("video-completed.json"), Download());

        await VideoClient(handler, Options(o =>
        {
            o.VideoResolution = "1080p";
            o.MaxVideoResolution = "1080p";
        })).GenerateAsync(TextRequest(), Token);

        using var body = Body(handler.Requests[0]);
        Assert.Equal("1080p", body.RootElement.GetProperty("generation_config").GetProperty("video_config").GetProperty("resolution").GetString());
    }

    [Fact]
    public async Task OtherInvalidRequestsFailBeforeTheNetwork()
    {
        var handler = Script(RespondOk("video-completed.json"));
        var client = VideoClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(TextRequest(aspect: "1:1"), Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(TextRequest() with { Prompt = "" }, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GenerateAsync(TextRequest() with { OutputStorageUri = "gs://bucket/out" }, Token));
        await Assert.ThrowsAsync<ArgumentException>(
            () => client.GenerateFromImageAsync(ImageRequest() with { ContentType = "image/gif" }, Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task GenerateAudioIsNotAPromiseOfSilenceAndTheTrackIsReported()
    {
        var handler = Script(RespondOk("video-completed.json"), Download(audio: true));

        var result = await VideoClient(handler).GenerateAsync(TextRequest() with { GenerateAudio = false }, Token);

        Assert.True(result.Video.HasAudioTrack);
    }

    [Theory]
    [InlineData("video-blocked.json", "safety_blocked")]
    [InlineData("video-failed.json", "generation_failed")]
    public async Task AFailedSyncRenderSurfacesItsStableCode(string fixture, string code)
    {
        var handler = Script(RespondOk(fixture));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(handler).GenerateAsync(TextRequest(), Token));

        Assert.Equal(code, exception.Code);
        Assert.False(exception.IsRetryable);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ASyncTimeoutAfterTheRequestLeftIsAnUnknownOutcomeWithoutAHandleAndNoReplay()
    {
        var handler = Script(_ => throw new TaskCanceledException("deadline"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(handler).GenerateAsync(TextRequest(), Token));

        Assert.True(exception.IsOutcomeUnknown);
        Assert.Equal("outcome_unknown", exception.Code);
        Assert.Null(exception.Handle);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ASyncAnswerThatIsNotFinishedIsAnUnknownOutcome()
    {
        var handler = Script(RespondOk("video-in-progress.json"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(handler).GenerateAsync(TextRequest(), Token));

        Assert.True(exception.IsOutcomeUnknown);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task QuotaAndServerErrorsOfTheCreateCallFollowTheSharedRules()
    {
        var quota = Script(Respond(HttpStatusCode.TooManyRequests, "error-429.json"));
        var down = Script(Respond(HttpStatusCode.BadGateway, "error-503.json"));

        var first = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(quota).GenerateAsync(TextRequest(), Token));
        var second = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(down).GenerateAsync(TextRequest(), Token));

        Assert.Equal("quota_rejected", first.Code);
        Assert.Equal("unavailable", second.Code);
        Assert.Equal(3, quota.Requests.Count);
    }

    [Fact]
    public async Task ARedirectOfTheCreateCallIsRefused()
    {
        var handler = Script(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("https://evil.example/x");
            return response;
        });

        var exception = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(handler).GenerateAsync(TextRequest(), Token));

        Assert.Equal("redirect_refused", exception.Code);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task MalformedJsonOfTheCreateCallIsAnInvalidResponse()
    {
        var handler = Script(RespondOk("malformed.json"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(handler).GenerateAsync(TextRequest(), Token));

        Assert.Equal("invalid_response", exception.Code);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task SmallInlineVideoIsAcceptedAndALargeOneIsRefused()
    {
        string Inline(byte[] file) => $$"""{"id":"v1_vid_0009","status":"completed","outputs":[{"type":"video","mime_type":"video/mp4","data":"{{Convert.ToBase64String(file)}}"}]}""";
        var small = Script(_ => HttpResponses.Json(HttpStatusCode.OK, Inline(Mp4(audio: false))));
        var large = Script(_ => HttpResponses.Json(HttpStatusCode.OK, Inline(Mp4(audio: false))));
        var notMp4 = Script(_ => HttpResponses.Json(HttpStatusCode.OK, Inline(new byte[64])));

        var result = await VideoClient(small).GenerateAsync(TextRequest(), Token);
        var tooLarge = await Assert.ThrowsAsync<GeminiException>(
            () => VideoClient(large, Options(o => o.MaxInlineVideoBytes = 30)).GenerateAsync(TextRequest(), Token));
        var invalid = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(notMp4).GenerateAsync(TextRequest(), Token));

        Assert.False(result.Video.HasAudioTrack);
        Assert.Single(small.Requests);
        Assert.Equal("response_too_large", tooLarge.Code);
        Assert.Equal("invalid_response", invalid.Code);
    }

    [Fact]
    public async Task ADownloadFromAHostOutsideTheAllowlistIsRefusedWithoutAnyRequestToIt()
    {
        var handler = Script(_ => HttpResponses.Json(
            HttpStatusCode.OK,
            """{"id":"v1","status":"completed","outputs":[{"type":"video","uri":"https://evil.example/video.mp4"}]}"""));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(handler).GenerateAsync(TextRequest(), Token));

        Assert.Equal("invalid_response", exception.Code);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AnOversizedDownloadIsRefused()
    {
        var handler = Script(RespondOk("video-completed.json"), Download());

        var exception = await Assert.ThrowsAsync<GeminiException>(
            () => VideoClient(handler, Options(o => o.MaxDownloadBytes = 20)).GenerateAsync(TextRequest(), Token));

        Assert.Equal("response_too_large", exception.Code);
    }

    [Fact]
    public async Task ADownloadThatIsNotAnMp4IsRefused()
    {
        var handler = Script(RespondOk("video-completed.json"), _ => HttpResponses.Json(HttpStatusCode.OK, "{\"name\":\"files/x\"}"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(handler).GenerateAsync(TextRequest(), Token));

        Assert.Equal("invalid_response", exception.Code);
    }

    [Fact]
    public async Task AMoreThanOnceRedirectedDownloadIsRefusedAndTheKeyStaysOnTheApiHost()
    {
        var hops = 0;
        var handler = Script(RespondOk("video-completed.json"), _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri($"https://cdn.example.test/hop{hops++}");
            return response;
        });
        var options = Options(o => o.AllowedDownloadHosts = [ApiHost, "cdn.example.test"]);

        var exception = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(handler, options).GenerateAsync(TextRequest(), Token));

        Assert.Equal("redirect_refused", exception.Code);
        Assert.Equal(ApiKey, handler.Requests[1].Header("x-goog-api-key"));
        Assert.All(handler.Requests.Skip(2), request => Assert.Null(request.Header("x-goog-api-key")));
    }

    // ----- background mode (StoreInteractions on) -----

    [Fact]
    public async Task SubmitAsync_ReturnsAHandleThatHoldsNoSecretAndSendsBackgroundAndStore()
    {
        var handler = Script(RespondOk("video-in-progress.json"));
        var client = VideoClient(handler, Stored());

        var handle = await ((IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)client)
            .SubmitAsync(TextRequest(), "ignored-key", Token);

        Assert.Equal("v1_vid_0002", handle.ProviderRequestId);
        Assert.Equal("google-gemini", handle.ProviderName);
        Assert.Equal("gemini-omni-1.2-flash", handle.ModelId);
        Assert.Equal("8", handle.ProviderData!["durationSeconds"]);
        Assert.DoesNotContain(ApiKey, JsonSerializer.Serialize(handle));
        using var body = Body(handler.Requests[0]);
        Assert.True(body.RootElement.GetProperty("background").GetBoolean());
        Assert.True(body.RootElement.GetProperty("store").GetBoolean());
        Assert.Null(handler.Requests[0].Header("Idempotency-Key"));
    }

    [Fact]
    public async Task SubmitAsyncWithoutStoredInteractionsIsNotSupportedAndSendsNothing()
    {
        var handler = Script(RespondOk("video-in-progress.json"));
        var client = VideoClient(handler);

        await Assert.ThrowsAsync<NotSupportedException>(() => ((IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>)client)
            .SubmitAsync(TextRequest(), null, Token));
        await Assert.ThrowsAsync<NotSupportedException>(() => ((IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult>)client)
            .SubmitAsync(ImageRequest(), null, Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AnotherClientInstanceResumesARenderByItsOperationName()
    {
        var submit = Script(RespondOk("video-in-progress.json"));
        var handle = await ((IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult>)VideoClient(submit, Stored()))
            .SubmitAsync(ImageRequest(), null, Token);

        var resume = Script(RespondOk("video-in-progress.json"), RespondOk("video-completed.json"), RespondOk("video-completed.json"), Download());
        var other = VideoClient(resume, Stored());
        var first = await other.GetStatusAsync(handle, Token);
        var second = await other.GetStatusAsync(handle, Token);
        var result = await other.GetResultAsync(handle, Token);

        Assert.Equal(GenerationJobState.InProgress, first.State);
        Assert.Equal(GenerationJobState.Completed, second.State);
        Assert.Equal(HttpMethod.Get, resume.Requests[0].Method);
        Assert.Equal($"{InteractionsPath}/v1_vid_0002", resume.Requests[0].Uri!.AbsolutePath);
        Assert.Equal(8, result.Video.DurationSeconds);
        Assert.Equal("gemini-omni-1.2-flash", result.ModelId);
    }

    [Theory]
    [InlineData("video-failed.json", "generation_failed")]
    [InlineData("video-blocked.json", "safety_blocked")]
    public async Task StatusMapsAFailedRenderToItsStableCode(string fixture, string code)
    {
        var client = VideoClient(Script(RespondOk(fixture)), Stored());
        var handle = new GenerationJobHandle("v1_vid_0002", "google-gemini");

        var status = await client.GetStatusAsync(handle, Token);

        Assert.Equal(GenerationJobState.Failed, status.State);
        Assert.Equal(code, status.FailureCode);
    }

    [Fact]
    public async Task GetResultOfARenderThatIsNotCompletedThrowsInvalidOperation()
    {
        var client = VideoClient(Script(RespondOk("video-in-progress.json")), Stored());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.GetResultAsync(new GenerationJobHandle("v1_vid_0002", "google-gemini"), Token));
    }

    [Fact]
    public async Task GenerateAsyncWithStoredInteractionsPollsUntilTheRenderCompletes()
    {
        var handler = Script(
            RespondOk("video-in-progress.json"), RespondOk("video-in-progress.json"), RespondOk("video-completed.json"), Download());

        var result = await VideoClient(handler, Stored()).GenerateAsync(TextRequest(), Token);

        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal("v1_vid_0001", result.Video.ProviderRequestId);
    }

    [Fact]
    public async Task APollingDeadlineIsAnUnknownOutcomeThatKeepsTheHandle()
    {
        var handler = Script(RespondOk("video-in-progress.json"));

        var exception = await Assert.ThrowsAsync<GeminiException>(
            () => VideoClient(handler, Stored(o => o.MaxPollAttempts = 2)).GenerateAsync(TextRequest(), Token));

        Assert.True(exception.IsOutcomeUnknown);
        Assert.Equal("v1_vid_0002", exception.Handle!.ProviderRequestId);
        Assert.IsType<TimeoutException>(exception.InnerException);
    }

    [Fact]
    public async Task AFailureWhilePollingCarriesTheHandle()
    {
        var handler = Script(RespondOk("video-in-progress.json"), RespondOk("video-blocked.json"));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(handler, Stored()).GenerateAsync(TextRequest(), Token));

        Assert.Equal("safety_blocked", exception.Code);
        Assert.Equal("v1_vid_0002", exception.Handle!.ProviderRequestId);
    }

    [Fact]
    public async Task WhenTheCallerCancelsWhileWaiting_TheRenderIsCancelledAtTheService()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var handler = Script(
            RespondOk("video-in-progress.json"),
            _ =>
            {
                cancelled.Cancel();
                return RespondOk("video-in-progress.json")(_);
            },
            _ => HttpResponses.Json(HttpStatusCode.OK, "{}"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => VideoClient(handler, Stored()).GenerateAsync(TextRequest(), cancelled.Token));

        var cancel = handler.Requests[^1];
        Assert.Equal(HttpMethod.Post, cancel.Method);
        Assert.Equal($"{InteractionsPath}/v1_vid_0002/cancel", cancel.Uri!.AbsolutePath);
    }

    [Fact]
    public async Task TheCoreCancelPortCancelsTheRender()
    {
        var handler = Script(_ => HttpResponses.Json(HttpStatusCode.OK, "{}"));
        ICancelableGenerationClient client = VideoClient(handler, Stored());

        await client.CancelAsync(new GenerationJobHandle("v1_vid_0002", "google-gemini"), Token);

        Assert.Equal($"{InteractionsPath}/v1_vid_0002/cancel", handler.Requests[0].Uri!.AbsolutePath);
    }

    [Theory]
    [InlineData(200, "cancelled")]
    [InlineData(400, "alreadycompleted")]
    [InlineData(404, "notfound")]
    public async Task CancelMapsTheAnswers(int status, string expected)
    {
        var handler = Script(_ => HttpResponses.Json((HttpStatusCode)status, "{}"));
        var client = VideoClient(handler, Stored());

        var outcome = await client.CancelAsync(new GenerationJobHandle("v1_vid_0002", "google-gemini"), Token);

        Assert.Equal(expected, outcome.ToString().ToLowerInvariant());
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal($"{InteractionsPath}/v1_vid_0002/cancel", handler.Requests[0].Uri!.AbsolutePath);
    }

    [Theory]
    [InlineData("other-provider", "v1_vid_0002")]
    [InlineData("google-gemini", "../files/steal")]
    [InlineData("google-gemini", "a/b")]
    [InlineData("google-gemini", "")]
    [InlineData("google-gemini", "id?x=1")]
    public async Task AHandleThatIsNotAGeminiInteractionIsRefusedBeforeTheNetwork(string provider, string id)
    {
        var handler = Script(RespondOk("video-completed.json"));
        var client = VideoClient(handler, Stored());
        var handle = new GenerationJobHandle(id, provider);

        await Assert.ThrowsAsync<ArgumentException>(() => client.GetStatusAsync(handle, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetResultAsync(handle, Token));
        await Assert.ThrowsAsync<ArgumentException>(() => client.CancelAsync(handle, Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TheInteractionsPrefixOfAnOperationNameIsAccepted()
    {
        var handler = Script(RespondOk("video-in-progress.json"));

        await VideoClient(handler, Stored()).GetStatusAsync(new GenerationJobHandle("interactions/v1_vid_0002", "google-gemini"), Token);

        Assert.Equal($"{InteractionsPath}/v1_vid_0002", handler.Requests[0].Uri!.AbsolutePath);
    }

    [Fact]
    public async Task TheKeyNeverAppearsInVideoErrors()
    {
        var handler = Script(_ => HttpResponses.Json(
            HttpStatusCode.BadRequest, $$$"""{"error":{"code":400,"message":"bad {{{ApiKey}}}","status":"INVALID_ARGUMENT"}}"""));

        var exception = await Assert.ThrowsAsync<GeminiException>(() => VideoClient(handler).GenerateAsync(TextRequest(), Token));

        Assert.DoesNotContain(ApiKey, exception.ToString());
    }
}
