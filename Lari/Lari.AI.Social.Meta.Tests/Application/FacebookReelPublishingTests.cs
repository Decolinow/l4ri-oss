using System.Net;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Ports;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

/// <summary>Reel publishing: start, upload, poll, finish and the reuse of the video id on retry.</summary>
public sealed class FacebookReelPublishingTests
{
    private static readonly byte[] Video = [10, 20, 30, 40, 50, 60];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (FacebookHarness Harness, FacebookReelServer Server) Create(MetaOptions? options = null)
    {
        var server = new FacebookReelServer();
        var harness = new FacebookHarness(server.Respond, options);
        harness.Storage.Add("vid-1", "video/mp4", Video);
        return (harness, server);
    }

    private static Lari.AI.Social.Domain.PublishableContent Reel(
        string caption = "My reel",
        string key = "idem-1",
        params (string Key, string Value)[] extra)
        => FacebookHarness.Content(
            caption,
            ["vid-1"],
            key,
            [("facebook.format", "reel"), .. extra]);

    [Fact]
    public async Task Reel_RunsStartUploadPollAndFinish_InThatOrder_AndReturnsTheVideoId()
    {
        var (harness, server) = Create();
        server.Status.Clear();
        server.Status.Enqueue(FacebookReelServer.StatusOf("upload_in_progress"));
        server.Status.Enqueue(FacebookReelServer.StatusOf("upload_complete"));

        var result = await harness.Adapter.PublishAsync(
            Reel(extra: [("facebook.title", "A title"), ("facebook.is_ai_generated", "true")]), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(FacebookReelServer.VideoId, result.ExternalPostId);
        Assert.Equal(
            [
                "START",
                "UPLOAD rupload.facebook.com/video-upload/v27.0/video-777",
                "STATUS /v27.0/video-777?fields=status",
                "STATUS /v27.0/video-777?fields=status",
                "FINISH",
            ],
            server.Calls);

        var start = FacebookHarness.Json(harness.Requests[0]);
        Assert.Equal("start", start.GetProperty("upload_phase").GetString());
        Assert.Equal("/v27.0/100000000000001/video_reels", harness.Requests[0].Uri!.AbsolutePath);

        var finish = FacebookHarness.Json(harness.Requests[^1]);
        Assert.Equal("/v27.0/100000000000001/video_reels", harness.Requests[^1].Uri!.AbsolutePath);
        Assert.Equal("finish", finish.GetProperty("upload_phase").GetString());
        Assert.Equal(FacebookReelServer.VideoId, finish.GetProperty("video_id").GetString());
        Assert.Equal("PUBLISHED", finish.GetProperty("video_state").GetString());
        Assert.Equal("My reel", finish.GetProperty("description").GetString());
        Assert.Equal("A title", finish.GetProperty("title").GetString());
        Assert.True(finish.GetProperty("is_ai_generated").GetBoolean());
    }

    [Fact]
    public async Task Reel_UploadsTheBytesWithOffsetFileSizeAndOAuthHeaders()
    {
        var (harness, _) = Create();

        await harness.Adapter.PublishAsync(Reel(), Ct);

        var upload = harness.Requests[1];
        Assert.Equal(HttpMethod.Post, upload.Method);
        Assert.Equal("OAuth " + FacebookHarness.Token, upload.Header("Authorization"));
        Assert.Equal("0", upload.Header("offset"));
        Assert.Equal(Video.Length.ToString(), upload.Header("file_size"));
        Assert.Equal(Video, upload.BodyBytes);
        Assert.Null(upload.Header("file_url"));
        Assert.Equal(1, harness.Storage.OpenReadCount);
    }

    [Fact]
    public async Task Reel_PollsWithABearerHeaderAndNeverPutsTheTokenInTheUrl()
    {
        var (harness, _) = Create();

        await harness.Adapter.PublishAsync(Reel(), Ct);

        var poll = harness.Requests.First(r => r.Method == HttpMethod.Get);
        Assert.Equal("Bearer " + FacebookHarness.Token, poll.Header("Authorization"));
        Assert.DoesNotContain(FacebookHarness.Token, poll.Uri!.ToString());
        Assert.DoesNotContain(FacebookHarness.Token, harness.Requests[1].Uri!.ToString());
    }

    [Fact]
    public async Task Reel_FinishesOnlyAfterTheUploadIsComplete()
    {
        var (harness, server) = Create();
        server.Status.Clear();
        server.Status.Enqueue(FacebookReelServer.StatusOf("processing"));
        server.Status.Enqueue(FacebookReelServer.StatusOf("upload_in_progress"));
        server.Status.Enqueue(FacebookReelServer.StatusOf("ready"));

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(["START", "UPLOAD", "STATUS", "STATUS", "STATUS", "FINISH"], server.Calls.Select(c => c.Split(' ')[0]));
    }

    [Fact]
    public async Task Reel_AcceptsACompletedUploadingPhaseAsComplete()
    {
        var (harness, server) = Create();
        server.Status.Clear();
        server.Status.Enqueue(FacebookReelServer.Json("""{"status":{"video_status":"processing","uploading_phase":{"status":"complete"}}}"""));

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task Reel_Unpublished_FinishesAsADraft()
    {
        var (harness, _) = Create();

        await harness.Adapter.PublishAsync(Reel(extra: [("facebook.publish_mode", "unpublished")]), Ct);

        Assert.Equal("DRAFT", FacebookHarness.Json(harness.Requests[^1]).GetProperty("video_state").GetString());
    }

    [Fact]
    public async Task Reel_WithoutAiFlagOrTitle_SendsNeitherField()
    {
        var (harness, _) = Create();

        await harness.Adapter.PublishAsync(Reel(), Ct);

        var finish = FacebookHarness.Json(harness.Requests[^1]);
        Assert.False(finish.TryGetProperty("is_ai_generated", out _));
        Assert.False(finish.TryGetProperty("title", out _));
    }

    [Fact]
    public async Task Reel_WithAiFlagFalse_SendsFalse()
    {
        var (harness, _) = Create();

        await harness.Adapter.PublishAsync(Reel(extra: [("facebook.is_ai_generated", "false")]), Ct);

        Assert.False(FacebookHarness.Json(harness.Requests[^1]).GetProperty("is_ai_generated").GetBoolean());
    }

    [Fact]
    public async Task Reel_WithAnEmptyCaption_OmitsTheDescription()
    {
        var (harness, _) = Create();

        await harness.Adapter.PublishAsync(Reel(caption: ""), Ct);

        Assert.False(FacebookHarness.Json(harness.Requests[^1]).TryGetProperty("description", out _));
    }

    [Fact]
    public async Task Reel_WithFileUrlMode_SendsTheUrlHeaderAndNoBody()
    {
        var (harness, _) = Create(new MetaOptions
        {
            AccessToken = FacebookHarness.Token,
            PageId = "100000000000001",
            ReelPollAttempts = 3,
            ReelPollIntervalSeconds = 0,
            ReelUploadViaFileUrl = true,
        });

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.True(result.IsSuccess);
        var upload = harness.Requests[1];
        Assert.Equal("https://cdn.example.com/signed/asset", upload.Header("file_url"));
        Assert.Empty(upload.BodyBytes);
        Assert.Null(upload.Header("file_size"));
        Assert.Equal(0, harness.Storage.OpenReadCount);
    }

    [Fact]
    public async Task Reel_WithFileUrlModeButNoPublicUrl_StreamsTheBytes()
    {
        var (harness, _) = Create(new MetaOptions
        {
            AccessToken = FacebookHarness.Token,
            PageId = "100000000000001",
            ReelPollAttempts = 3,
            ReelPollIntervalSeconds = 0,
            ReelUploadViaFileUrl = true,
        });
        harness.Storage.PublicUrl = null;

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(Video, harness.Requests[1].BodyBytes);
    }

    [Fact]
    public async Task Reel_NeverSendsTheTokenToAHostOutsideFacebook()
    {
        var (harness, server) = Create();
        server.Start.Clear();
        server.Start.Enqueue(FacebookReelServer.Json("""{"video_id":"video-777","upload_url":"https://attacker.example.com/steal"}"""));

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("rupload.facebook.com", harness.Requests[1].Uri!.Host);
        Assert.Equal("/video-upload/v27.0/video-777", harness.Requests[1].Uri!.AbsolutePath);
    }

    [Fact]
    public async Task Reel_StatusError_IsAPermanentProcessingFailure_AndNeverFinishes()
    {
        var (harness, server) = Create();
        server.Status.Clear();
        server.Status.Enqueue(FacebookReelServer.StatusOf("error"));

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.False(result.IsSuccess);
        Assert.Equal("facebook_processing_failed", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.DoesNotContain("FINISH", server.Calls);
        Assert.Null(await harness.Sessions.GetAsync(FacebookHarness.TenantId, "100000000000001:idem-1", Ct));
    }

    [Fact]
    public async Task Reel_StatusExpired_IsAPermanentUploadFailure_AndNeverFinishes()
    {
        var (harness, server) = Create();
        server.Status.Clear();
        server.Status.Enqueue(FacebookReelServer.StatusOf("expired"));

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.Equal("facebook_upload_failed", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.DoesNotContain("FINISH", server.Calls);
    }

    [Fact]
    public async Task Reel_StillProcessingAfterTheAttempts_IsRetryable_AndKeepsTheSession()
    {
        var (harness, server) = Create();
        server.Status.Clear();
        server.Status.Enqueue(FacebookReelServer.StatusOf("upload_in_progress"));

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.False(result.IsSuccess);
        Assert.Equal("facebook_reel_not_ready", result.ErrorCode);
        Assert.True(result.Retryable);
        Assert.Equal(3, server.Calls.Count(c => c.StartsWith("STATUS", StringComparison.Ordinal)));
        Assert.DoesNotContain("FINISH", server.Calls);
        var session = await harness.Sessions.GetAsync(FacebookHarness.TenantId, "100000000000001:idem-1", Ct);
        Assert.Equal(new FacebookReelSession(FacebookReelServer.VideoId, "https://rupload.facebook.com/video-upload/v27.0/video-777", true), session);
    }

    [Fact]
    public async Task Retry_AfterANotReadyReel_ReusesTheVideoId_AndNeitherStartsNorUploadsAgain()
    {
        var (harness, server) = Create();
        server.Status.Clear();
        server.Status.Enqueue(FacebookReelServer.StatusOf("upload_in_progress"));
        var first = await harness.Adapter.PublishAsync(Reel(), Ct);
        Assert.Equal("facebook_reel_not_ready", first.ErrorCode);
        server.Calls.Clear();
        server.Status.Clear();
        server.Status.Enqueue(FacebookReelServer.StatusOf("ready"));

        var second = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.True(second.IsSuccess);
        Assert.Equal(FacebookReelServer.VideoId, second.ExternalPostId);
        Assert.Equal(["STATUS", "FINISH"], server.Calls.Select(c => c.Split(' ')[0]));
        Assert.Equal(1, harness.Storage.OpenReadCount);
    }

    [Fact]
    public async Task Retry_AfterAFailedUpload_ReusesTheVideoId_AndUploadsAgain()
    {
        var (harness, server) = Create();
        server.Upload.Clear();
        server.Upload.Enqueue(FacebookReelServer.Json("""{"debug_info":{"type":"PartialRequestError"}}""", HttpStatusCode.BadRequest));
        var first = await harness.Adapter.PublishAsync(Reel(), Ct);
        Assert.False(first.IsSuccess);
        Assert.DoesNotContain("STATUS", server.Calls.Select(c => c.Split(' ')[0]));
        server.Calls.Clear();
        server.Upload.Clear();
        server.Upload.Enqueue(FacebookReelServer.Json("""{"success":true}"""));

        var second = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.True(second.IsSuccess);
        Assert.Equal(["UPLOAD", "STATUS", "FINISH"], server.Calls.Select(c => c.Split(' ')[0]));
        Assert.Equal(2, harness.Storage.OpenReadCount);
    }

    [Fact]
    public async Task Retry_AfterAFailedFinish_ReusesTheVideoId()
    {
        var (harness, server) = Create();
        server.Finish.Clear();
        server.Finish.Enqueue(FacebookReelServer.Json("""{"error":{"message":"Temporary","code":2}}""", HttpStatusCode.InternalServerError));
        var first = await harness.Adapter.PublishAsync(Reel(), Ct);
        Assert.False(first.IsSuccess);
        server.Calls.Clear();
        server.Finish.Clear();
        server.Finish.Enqueue(FacebookReelServer.Json("""{"success":true}"""));

        var second = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.True(second.IsSuccess);
        Assert.DoesNotContain("START", server.Calls);
        Assert.Equal(FacebookReelServer.VideoId, second.ExternalPostId);
    }

    [Fact]
    public async Task AfterASuccess_TheSessionIsForgotten_SoANewKeyOpensANewSession()
    {
        var (harness, server) = Create();

        await harness.Adapter.PublishAsync(Reel(key: "idem-1"), Ct);
        Assert.Null(await harness.Sessions.GetAsync(FacebookHarness.TenantId, "100000000000001:idem-1", Ct));
        await harness.Adapter.PublishAsync(Reel(key: "idem-2"), Ct);

        Assert.Equal(2, server.Calls.Count(c => c == "START"));
    }

    [Fact]
    public async Task Sessions_AreScopedByTenantAndKey()
    {
        var (harness, server) = Create();
        server.Status.Clear();
        server.Status.Enqueue(FacebookReelServer.StatusOf("upload_in_progress"));
        await harness.Adapter.PublishAsync(Reel(key: "idem-1"), Ct);

        Assert.NotNull(await harness.Sessions.GetAsync(FacebookHarness.TenantId, "100000000000001:idem-1", Ct));
        Assert.Null(await harness.Sessions.GetAsync("tenant-b", "100000000000001:idem-1", Ct));
        Assert.Null(await harness.Sessions.GetAsync(FacebookHarness.TenantId, "100000000000001:idem-2", Ct));
    }

    [Fact]
    public async Task Reel_StartFailure_ReturnsItWithoutUploading()
    {
        var (harness, server) = Create();
        server.Start.Clear();
        server.Start.Enqueue(FacebookReelServer.Json("""{"error":{"message":"Bad","code":100}}""", HttpStatusCode.BadRequest));

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(["START"], server.Calls);
    }

    [Fact]
    public async Task Reel_StartWithoutAVideoId_FailsAsInvalidStartResponse()
    {
        var (harness, server) = Create();
        server.Start.Clear();
        server.Start.Enqueue(FacebookReelServer.Json("{}"));

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.Equal("invalid_start_response", result.ErrorCode);
    }

    [Fact]
    public async Task Reel_FinishWithoutSuccess_FailsAsInvalidFinishResponse()
    {
        var (harness, server) = Create();
        server.Finish.Clear();
        server.Finish.Enqueue(FacebookReelServer.Json("""{"success":false}"""));

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.Equal("invalid_finish_response", result.ErrorCode);
        Assert.NotNull(await harness.Sessions.GetAsync(FacebookHarness.TenantId, "100000000000001:idem-1", Ct));
    }

    [Fact]
    public async Task Reel_UploadWithoutSuccess_IsARetryableUploadFailure()
    {
        var (harness, server) = Create();
        server.Upload.Clear();
        server.Upload.Enqueue(FacebookReelServer.Json("""{"success":false}"""));

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.Equal("facebook_upload_failed", result.ErrorCode);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task Reel_TransportFailure_IsRetryable_AndKeepsTheSession()
    {
        var calls = 0;
        var harness = new FacebookHarness(request =>
        {
            calls++;
            return calls == 1
                ? FacebookReelServer.Json("""{"video_id":"video-777"}""")
                : throw new HttpRequestException("connection reset");
        });
        harness.Storage.Add("vid-1", "video/mp4", Video);

        var result = await harness.Adapter.PublishAsync(Reel(), Ct);

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.True(result.Retryable);
        Assert.NotNull(await harness.Sessions.GetAsync(FacebookHarness.TenantId, "100000000000001:idem-1", Ct));
    }

    [Fact]
    public async Task Reel_WithAnImageAsset_FailsAsInvalidAsset_WithoutARequest()
    {
        var (harness, server) = Create();
        harness.Storage.Add("img-1", "image/png", Video);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("x", ["img-1"], "idem-1", ("facebook.format", "reel")), Ct);

        Assert.Equal("invalid_asset", result.ErrorCode);
        Assert.Empty(server.Calls);
    }

    [Fact]
    public async Task Reel_WithoutAVideo_FailsAsInvalidAsset()
    {
        var (harness, server) = Create();

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("x", [], "idem-1", ("facebook.format", "reel")), Ct);

        Assert.Equal("invalid_asset", result.ErrorCode);
        Assert.Empty(server.Calls);
    }

    [Fact]
    public async Task Reel_ClientCalledDirectlyWithoutMedia_FailsAsMediaRequired()
    {
        var (harness, server) = Create();

        var result = await harness.Client.PublishAsync(Reel(), "idem-1", Ct);

        Assert.Equal("media_required", result.ErrorCode);
        Assert.Empty(server.Calls);
    }

    [Fact]
    public async Task Reel_ALinkIsRejected()
    {
        var (harness, server) = Create();

        var result = await harness.Adapter.PublishAsync(Reel(extra: [("facebook.link", "https://example.com/a")]), Ct);

        Assert.Equal("facebook_link_not_allowed", result.ErrorCode);
        Assert.Empty(server.Calls);
    }

    [Fact]
    public async Task Reel_WorksWithoutASessionStore()
    {
        var server = new FacebookReelServer();
        var storage = new FakeFacebookStorage();
        storage.Add("vid-1", "video/mp4", Video);
        var client = new Lari.AI.Social.Meta.Infrastructure.MetaGraphApiClient(
            new HttpClient(new Lari.AI.Testing.Http.FakeHttpMessageHandler(server.Respond)) { BaseAddress = new Uri("https://graph.facebook.com") },
            Microsoft.Extensions.Options.Options.Create(new MetaOptions { AccessToken = "t", PageId = "100000000000001", ReelPollIntervalSeconds = 0 }));
        var adapter = new Meta.Application.MetaContentPublishingAdapter(
            client, storageResolver: new RecordingStorageUsageResolver((FacebookHarness.TenantId, storage)));

        var result = await adapter.PublishAsync(Reel(), Ct);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task InMemorySessionStore_ForgetsAnExpiredSession()
    {
        var time = new ManualTime();
        var store = new Lari.AI.Social.Meta.Infrastructure.InMemoryFacebookReelSessionStore(time);
        await store.SetAsync("t", "k", new FacebookReelSession("v", null, false), time.GetUtcNow().AddHours(1), Ct);

        Assert.NotNull(await store.GetAsync("t", "k", Ct));
        time.Advance(TimeSpan.FromHours(2));
        Assert.Null(await store.GetAsync("t", "k", Ct));
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now = _now.Add(by);
    }
}
