using System.Text.Json;
using Lari.AI.Core.Generation.Domain;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Testing.Http;
using Xunit;
using static Lari.AI.Providers.HeyGen.Tests.HeyGenTestSupport;

namespace Lari.AI.Providers.HeyGen.Tests;

public sealed class HeyGenTalkingAvatarClientTests
{
    private static JsonElement Body(FakeHttpMessageHandler handler, int index = 0)
        => JsonDocument.Parse(handler.Requests[index].Body).RootElement.Clone();

    [Fact]
    public async Task SubmitAsync_WithImageUrlAndAudioUrl_SendsNoScript()
    {
        var handler = Handler();

        await Client(handler).SubmitAsync(UrlAudioRequest(), cancellationToken: TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/v3/videos", request.Uri!.AbsolutePath);
        Assert.Equal("secret", request.Header("x-api-key"));
        Assert.Null(request.Header("Authorization"));
        var body = Body(handler);
        Assert.Equal("image", body.GetProperty("type").GetString());
        Assert.Equal("url", body.GetProperty("image").GetProperty("type").GetString());
        Assert.Equal(SignedImage, body.GetProperty("image").GetProperty("url").GetString());
        Assert.Equal(SignedAudio, body.GetProperty("audio_url").GetString());
        Assert.False(body.TryGetProperty("script", out _));
        Assert.False(body.TryGetProperty("voice_id", out _));
        Assert.Equal("9:16", body.GetProperty("aspect_ratio").GetString());
        Assert.Equal("720p", body.GetProperty("resolution").GetString());
        Assert.Equal("cover", body.GetProperty("fit").GetString());
    }

    [Fact]
    public async Task SubmitAsync_WithScriptAndVoice_SendsNoAudio()
    {
        var handler = Handler(create: "create-image-script-success.json");

        await Client(handler).SubmitAsync(ScriptRequest(), cancellationToken: TestContext.Current.CancellationToken);

        var body = Body(handler);
        Assert.Equal("Hello there", body.GetProperty("script").GetString());
        Assert.Equal("voice-1", body.GetProperty("voice_id").GetString());
        Assert.False(body.TryGetProperty("audio_url", out _));
        Assert.False(body.TryGetProperty("audio_asset_id", out _));
    }

    [Fact]
    public async Task SubmitAsync_WithScriptAndNoVoice_UsesTheDefaultVoice()
    {
        var handler = Handler(create: "create-image-script-success.json");
        var client = Client(handler, Options(o => o.DefaultVoiceId = "voice-default"));

        await client.SubmitAsync(
            new TalkingAvatarGenerationRequest(ImageUri: SignedImage, ScriptText: "Hello"),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("voice-default", Body(handler).GetProperty("voice_id").GetString());
    }

    [Fact]
    public async Task SubmitAsync_SendsTheIdempotencyKeyHeader()
    {
        var withKey = Handler();
        var withoutKey = Handler();

        await Client(withKey).SubmitAsync(UrlAudioRequest(), "attempt-1", TestContext.Current.CancellationToken);
        await Client(withoutKey).SubmitAsync(UrlAudioRequest(), null, TestContext.Current.CancellationToken);

        Assert.Equal("attempt-1", withKey.Requests[0].Header("Idempotency-Key"));
        Assert.Null(withoutKey.Requests[0].Header("Idempotency-Key"));
    }

    [Fact]
    public async Task SubmitAsync_OmitsEngineExpressivenessAndMotionPromptByDefault()
    {
        var handler = Handler();

        await Client(handler).SubmitAsync(UrlAudioRequest(), cancellationToken: TestContext.Current.CancellationToken);

        var body = Body(handler);
        Assert.False(body.TryGetProperty("engine", out _));
        Assert.False(body.TryGetProperty("expressiveness", out _));
        Assert.False(body.TryGetProperty("motion_prompt", out _));
        Assert.False(body.TryGetProperty("caption", out _));
    }

    [Fact]
    public async Task SubmitAsync_SendsEngineExpressivenessAndMotionPromptWhenGiven()
    {
        var handler = Handler();
        var client = Client(handler, Options(o => o.Engine = "avatar_iv"));
        var request = UrlAudioRequest() with { Expressiveness = "high", Prompt = "nods slowly" };

        var handle = await client.SubmitAsync(request, cancellationToken: TestContext.Current.CancellationToken);

        var body = Body(handler);
        Assert.Equal("""{"type":"avatar_iv"}""", body.GetProperty("engine").GetRawText());
        Assert.Equal("high", body.GetProperty("expressiveness").GetString());
        Assert.Equal("nods slowly", body.GetProperty("motion_prompt").GetString());
        Assert.Equal("avatar_iv", handle.ModelId);
    }

    [Fact]
    public async Task SubmitAsync_WithCaptions_AsksForAnSrtSidecar()
    {
        var handler = Handler();

        await Client(handler).SubmitAsync(UrlAudioRequest(captions: true), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("srt", Body(handler).GetProperty("caption").GetProperty("file_format").GetString());
    }

    [Fact]
    public async Task SubmitAsync_ReturnsTheVideoIdAsTheHandle()
    {
        var handle = await Client(Handler()).SubmitAsync(UrlAudioRequest(), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("vid-1", handle.ProviderRequestId);
        Assert.Equal("heygen", handle.ProviderName);
        Assert.Equal("heygen-video", handle.ModelId);
        Assert.Equal("Resolution capped at 720p for this plan.", handle.ProviderData!["resolutionNote"]);
    }

    [Theory]
    [InlineData("""{"data":{"video_id":"vid-1","status":"waiting"}}""")]
    [InlineData("""{"data":{"video_id":"vid-1","status":"pending"}}""")]
    [InlineData("""{"data":{"video_id":"vid-1","status":"processing"}}""")]
    [InlineData("""{"data":{"video_id":"vid-1","status":"some_new_status"}}""")]
    public async Task GetStatusAsync_TreatsWaitingPendingProcessingAndUnknownAsInProgress(string body)
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(System.Net.HttpStatusCode.OK, body));

        var status = await Client(handler).GetStatusAsync(StoredHandle(), TestContext.Current.CancellationToken);

        Assert.Equal(GenerationJobState.InProgress, status.State);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/v3/videos/vid-1", request.Uri!.AbsolutePath);
        Assert.Equal("secret", request.Header("x-api-key"));
    }

    [Fact]
    public async Task GetStatusAsync_CarriesTheResolutionNote()
    {
        var handler = Handler(_ => "get-processing.json");

        var status = await Client(handler).GetStatusAsync(
            StoredHandle("Resolution capped at 720p for this plan."), TestContext.Current.CancellationToken);

        Assert.Equal("Resolution capped at 720p for this plan.", status.Note);
    }

    [Fact]
    public async Task GetResultAsync_ReturnsVideoThumbnailSubtitleAndDuration()
    {
        var handler = Handler();

        var result = await Client(handler).GetResultAsync(StoredHandle(), TestContext.Current.CancellationToken);

        Assert.Equal("heygen", result.ProviderName);
        Assert.Null(result.ModelId);
        Assert.Equal(FixtureFile.ReadBytes("output.mp4"), result.Video.Content);
        Assert.Equal("video/mp4", result.Video.ContentType);
        Assert.Equal(12, result.Video.DurationSeconds);
        Assert.Equal(12.4, result.Video.Usage?.DurationSeconds);
        Assert.False(result.Video.DurationIsEstimated);
        Assert.Equal("vid-1", result.Video.ProviderRequestId);
        Assert.Equal(FixtureFile.ReadBytes("thumb.png"), result.Video.Thumbnail);
        Assert.Equal("image/png", result.Video.ThumbnailContentType);
        Assert.Equal(FixtureFile.ReadBytes("captions.srt"), result.Video.Subtitle);
        Assert.Equal("application/x-subrip", result.Video.SubtitleContentType);
        Assert.All(handler.Requests.Where(r => r.Uri!.Host == "files.heygen.ai"), r => Assert.Null(r.Header("x-api-key")));
    }

    [Fact]
    public async Task GetResultAsync_WhenTheThumbnailCannotBeFetched_StillReturnsThePaidVideoAndTheSubtitle()
    {
        var handler = Handler(status: _ => "get-completed-forbidden-thumbnail.json");

        var result = await Client(handler).GetResultAsync(StoredHandle(), TestContext.Current.CancellationToken);

        Assert.Equal(FixtureFile.ReadBytes("output.mp4"), result.Video.Content);
        Assert.Null(result.Video.Thumbnail);
        Assert.Equal(FixtureFile.ReadBytes("captions.srt"), result.Video.Subtitle);
        Assert.DoesNotContain(handler.Requests, r => r.Uri!.Host == "forbidden.example");
    }

    [Fact]
    public async Task GetResultAsync_WhenCompletedWithoutAVideoUrl_SaysSoInsteadOfNotCompleted()
    {
        var handler = Handler(status: _ => "get-completed-no-url.json");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Client(handler).GetResultAsync(StoredHandle(), TestContext.Current.CancellationToken));

        Assert.Contains("no video URL", exception.Message);
    }

    [Fact]
    public async Task GetResultAsync_WithoutAReportedDuration_UsesTheRequestedOneAndMarksItEstimated()
    {
        var handler = Handler(status: _ => "get-completed-no-duration.json");

        var result = await Client(handler).GetResultAsync(StoredHandle(), TestContext.Current.CancellationToken);

        Assert.Equal(12, result.Video.DurationSeconds);
        Assert.True(result.Video.DurationIsEstimated);
        Assert.Null(result.Video.Usage);
    }

    [Fact]
    public async Task GetResultAsync_WithNeitherADurationNorARequestedOne_FallsBackToFiveSecondsInsteadOfZero()
    {
        var handler = Handler(status: _ => "get-completed-no-duration.json");
        var bare = new GenerationJobHandle("vid-1", "heygen", null, new Dictionary<string, string>());

        var result = await Client(handler).GetResultAsync(bare, TestContext.Current.CancellationToken);

        Assert.Equal(5, result.Video.DurationSeconds);
        Assert.True(result.Video.DurationIsEstimated);
    }

    [Fact]
    public async Task GetResultAsync_OfAJobThatIsNotCompleted_Throws()
    {
        var handler = Handler(_ => "get-processing.json");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Client(handler).GetResultAsync(StoredHandle(), TestContext.Current.CancellationToken));
        Assert.DoesNotContain(handler.Requests, r => r.Uri!.Host == "files.heygen.ai");
    }

    [Fact]
    public async Task ARenderSubmittedBeforeARestartIsFetchedByHandle()
    {
        var stored = await Client(Handler()).SubmitAsync(UrlAudioRequest(), "attempt-1", TestContext.Current.CancellationToken);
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
    public async Task GenerateAsync_SubmitsPollsAndDownloads()
    {
        var handler = Handler(call => call < 2 ? "get-processing.json" : "get-completed.json");

        var result = await ((ITalkingAvatarGenerationClient)Client(handler))
            .GenerateAsync(UrlAudioRequest(), TestContext.Current.CancellationToken);

        Assert.Equal(FixtureFile.ReadBytes("output.mp4"), result.Video.Content);
        // Three polls, plus one status check inside GetResultAsync.
        Assert.Equal(4, handler.Requests.Count(r => r.Method == HttpMethod.Get && r.Uri!.Host == "api.heygen.com"));
    }

    public static TheoryData<TalkingAvatarGenerationRequest> InvalidRequests() => new()
    {
        new TalkingAvatarGenerationRequest(ImageUri: SignedImage),
        new TalkingAvatarGenerationRequest(ImageUri: SignedImage, AudioUri: SignedAudio, ScriptText: "x", VoiceProfileId: "v"),
        new TalkingAvatarGenerationRequest(ImageUri: "http://storage.example.test/face.png", AudioUri: SignedAudio),
        new TalkingAvatarGenerationRequest(ImageUri: SignedImage, ScriptText: new string('a', 5001), VoiceProfileId: "v"),
        new TalkingAvatarGenerationRequest(ImageUri: SignedImage, AudioUri: SignedAudio, AvatarId: "avatar-1"),
        new TalkingAvatarGenerationRequest(ImageUri: SignedImage, AudioUri: SignedAudio, AspectRatio: "4:3"),
        new TalkingAvatarGenerationRequest(ImageUri: SignedImage, AudioUri: SignedAudio, Resolution: "8k"),
        new TalkingAvatarGenerationRequest(ImageUri: SignedImage, AudioUri: SignedAudio, DurationSeconds: 181),
        new TalkingAvatarGenerationRequest(Video: [1, 2, 3], VideoContentType: "video/mp4", AudioUri: SignedAudio)
    };

    [Theory]
    [MemberData(nameof(InvalidRequests))]
    public async Task InvalidRequestsFailBeforeAnyRequest(TalkingAvatarGenerationRequest request)
    {
        var handler = Handler();

        await Assert.ThrowsAsync<ArgumentException>(
            () => Client(handler).SubmitAsync(request, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AStoredAvatarIsAcceptedWhenEnabled()
    {
        var handler = Handler();
        var client = Client(handler, Options(o => o.EnablePersistentAvatars = true));

        await client.SubmitAsync(
            new TalkingAvatarGenerationRequest(AudioUri: SignedAudio, AvatarId: "avatar-1"),
            cancellationToken: TestContext.Current.CancellationToken);

        var body = Body(handler);
        Assert.Equal("avatar", body.GetProperty("type").GetString());
        Assert.Equal("avatar-1", body.GetProperty("avatar_id").GetString());
    }
}
