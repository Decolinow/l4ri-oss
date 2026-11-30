using System.Globalization;
using System.Net;
using System.Text.Json;
using Lari.AI.LiveSuites;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.YouTube.Application;
using Lari.AI.Social.YouTube.Infrastructure;
using Lari.AI.Social.YouTube.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.YouTube.Tests.Live;

/// <summary>Step names of the YouTube live suite.</summary>
internal static class YouTubeSteps
{
    public const string PrivateUploadStatusDelete = "private-upload-status-delete";
    public const string BadToken = "bad-token";

    public static readonly string[] All = [PrivateUploadStatusDelete, BadToken];

    /// <summary>Steps that upload nothing: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [BadToken];
}

/// <summary>The clients of one container built for the YouTube suite.</summary>
internal sealed class YouTubeClients(ServiceProvider provider, LiveHeaderLog headers) : IDisposable
{
    public ServiceProvider Provider => provider;

    public YouTubeContentPublishingAdapter Publisher { get; } = provider.GetServices<IContentPublishingAdapter>().OfType<YouTubeContentPublishingAdapter>().Single();

    public YouTubePublishingStatusAdapter Status { get; } = provider.GetRequiredService<YouTubePublishingStatusAdapter>();

    public IYouTubeVideoDeleteClient Delete { get; } = provider.GetRequiredService<IYouTubeVideoDeleteClient>();

    public LiveHeaderLog Headers { get; } = headers;

    public void Dispose() => provider.Dispose();
}

/// <summary>
/// The configuration and shared state of one run of the YouTube live suite. The upload is always <c>private</c> (the suite never
/// sets another privacy status), <c>made_for_kids=false</c> and <c>contains_synthetic_media=true</c>, and the video is deleted at
/// the end of the scenario through the adapter's own <see cref="IYouTubeVideoDeleteClient"/> (so the delete route and the
/// <c>youtube.force-ssl</c> scope are verified too), with a fallback delete in a <c>finally</c>. A run uploads at most once
/// (1 unit of the separate <c>videos.insert</c> allocation; a delete is 50 units and a status read 1 unit of the general default of 10,000 per day) and records the estimated quota used.
/// </summary>
internal sealed class YouTubeLiveRun
{
    public const string DryBaseUrl = "https://" + YouTubeFakeApi.Host;
    public const string TenantId = "live-test";
    public const string BadToken = "invalid-token-not-real-0123456789";
    public const int DefaultMaxActions = 4;

    private static readonly Lazy<YouTubeLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));
    private int _uploads;

    private YouTubeLiveRun(LiveSuite suite, YouTubeFakeApi? fake)
    {
        Suite = suite;
        Fake = fake;
        Budget = new LiveActionBudget(suite, DefaultMaxActions);
        Report = new LiveReport(suite);
    }

    public static YouTubeLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    public LiveActionBudget Budget { get; }

    public LiveReport Report { get; }

    public YouTubeFakeApi? Fake { get; }

    public static YouTubeLiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create(
            "youtube", env, YouTubeSteps.All, YouTubeSteps.Free,
            dryDefaults: new Dictionary<string, string> { ["VIDEO_FILE"] = "dry-run-in-memory" },
            secretSuffixes: ["API_KEY"]);
        return new YouTubeLiveRun(suite, suite.DryRun ? new YouTubeFakeApi() : null);
    }

    public static YouTubeLiveRun Begin(string step, params string[] required)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, 0m, required);
        return run;
    }

    private LiveMediaStorage VideoStorage(bool tiny)
        => Suite.DryRun || tiny
            ? LiveMediaStorage.FromBytes("live-video", "video/mp4", LiveMediaStorage.TinyMp4())
            : LiveMediaStorage.FromFile("live-video", "video/mp4", Suite.Variable("VIDEO_FILE")!);

    /// <summary>Builds the container of the YouTube module over the live or the fake upstream.</summary>
    public YouTubeClients Build(string? token = null, bool tinyVideo = false)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:youtube:ApiBaseUrl"] = Suite.BaseUrl("https://www.googleapis.com", DryBaseUrl),
            ["Modules:youtube:AccessToken"] = token ?? Suite.ApiKey,
            ["Modules:youtube:PrivacyStatus"] = "private",
            ["Modules:youtube:RequestTimeoutSeconds"] = "30",
        }).Build();
        var log = new LiveHeaderLog();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddYouTube(configuration);
        services.AddSingleton<IStorageUsageResolver>(new LiveStorageResolver(VideoStorage(tinyVideo)));
        services.AddHttpClient<IYouTubeUploadClient, YouTubeDataApiUploadClient>().AddHttpMessageHandler(() => new LiveHeaderProbe(log));
        services.AddHttpClient<IYouTubeVideoDeleteClient, YouTubeDataApiVideoDeleteClient>().AddHttpMessageHandler(() => new LiveHeaderProbe(log));
        services.AddHttpClient<YouTubePublishingStatusAdapter>().AddHttpMessageHandler(() => new LiveHeaderProbe(log));
        services.RouteLiveHttp(Suite, () => Fake!.Handler, Budget);
        return new YouTubeClients(services.BuildServiceProvider(), log);
    }

    private static PublishableContent Content() => new(
        "youtube", $"l4ri live contract check {Guid.NewGuid():N}", ["live-video"],
        PlatformMetadata: new Dictionary<string, string>
        {
            ["youtube.privacy_status"] = "private",
            ["youtube.made_for_kids"] = "false",
            ["youtube.contains_synthetic_media"] = "true",
        },
        IdempotencyKey: $"l4ri-live-{Guid.NewGuid():N}", TenantId: TenantId);

    /// <summary>
    /// Uploads one private video, reads its status until it is uploaded or processed (or the scenario time limit ends), deletes it with
    /// the adapter's own delete client and reads it again. At most one upload per run.
    /// </summary>
    public async Task UploadsAPrivateVideoReadsItAndDeletesItAsync(LiveScenario s)
    {
        const string step = YouTubeSteps.PrivateUploadStatusDelete;
        if (Interlocked.Increment(ref _uploads) > 1) throw new InvalidOperationException("The YouTube suite uploads at most one video per run (quota).");
        using var c = Build();
        var content = Content();
        string? videoId = null;
        var deleted = false;
        var statusReads = 0;
        var deleteCalls = 0;
        try
        {
            var published = await c.Publisher.PublishAsync(content, s.Token);
            Assert.True(published.IsSuccess, $"The upload was refused: {published.ErrorCode}.");
            videoId = published.ExternalPostId;
            Assert.False(string.IsNullOrWhiteSpace(videoId));
            Report.Observe(s, step, "upload", $"accepted; video_id_length={videoId!.Length}; privacy=private; made_for_kids=false; contains_synthetic_media=true");

            PublishingStatusSnapshot? status = null;
            for (var attempt = 0; attempt < 6; attempt++)
            {
                status = await c.Status.GetStatusAsync(new PublishingStatusRequest("youtube", videoId, content.PlatformMetadata, TenantId), s.Token);
                statusReads++;
                if (status.Status is PublishingRemoteStatus.Published or PublishingRemoteStatus.Failed or PublishingRemoteStatus.NotFound) break;
                await Task.Delay(Suite.DryRun ? TimeSpan.Zero : TimeSpan.FromSeconds(5), s.Token);
            }

            Report.Observe(s, step, "status", $"{status!.Status}; code={status.ErrorCode ?? "none"}");
            Report.Observe(s, step, "permalink", status.PermalinkUrl is null ? "none" : "present with the expected watch URL shape: " + status.PermalinkUrl.StartsWith("https://www.youtube.com/watch?v=", StringComparison.Ordinal));

            deleteCalls++;
            var delete = await DeleteAsync(c, videoId, content);
            deleted = delete.IsGone;
            Report.Observe(s, step, "delete", $"{delete.Status}; code={delete.ErrorCode ?? "none"}");
            Assert.True(delete.IsGone, $"The video could not be deleted: {delete.ErrorCode}. Delete it in YouTube Studio.");

            var after = await c.Status.GetStatusAsync(new PublishingStatusRequest("youtube", videoId, content.PlatformMetadata, TenantId), s.Token);
            statusReads++;
            Report.Observe(s, step, "status_after_delete", $"{after.Status}; code={after.ErrorCode ?? "none"}");
        }
        finally
        {
            if (videoId is not null && !deleted)
            {
                deleteCalls++;
                var fallback = await DeleteAsync(c, videoId, content);
                deleted = fallback.IsGone;
                Report.Observe(s, step, "cleanup_delete", $"{fallback.Status}; code={fallback.ErrorCode ?? "none"}");
            }

            // Data API costs: videos.insert 1 unit of its own separate allocation, videos.delete 50 and videos.list 1 of the general
            // default of 10,000 per day. Compare with the Google Cloud console.
            var uploads = videoId is null ? 0 : 1;
            var quota = (deleteCalls * 50) + statusReads;
            Report.Observe(s, step, "estimated_quota_units", quota.ToString(CultureInfo.InvariantCulture) + " general units of the default 10,000 per day plus " + uploads.ToString(CultureInfo.InvariantCulture) + " upload of the separate videos.insert allocation (read the real figure from the console)");
            ObserveHeaders(s, step, c);
            if (videoId is not null && !deleted)
            {
                throw new LiveScenarioException("The test video could not be deleted (<youtube-video-1>). Delete it in YouTube Studio; it is private.");
            }
        }
    }

    private async Task<YouTubeVideoDeleteResult> DeleteAsync(YouTubeClients c, string videoId, PublishableContent content)
    {
        using var exempt = Budget.Exempt();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await c.Delete.DeleteVideoAsync(new YouTubeVideoDeleteRequest(videoId, TenantId, content.PlatformMetadata), limit.Token);
    }

    private void ObserveHeaders(LiveScenario s, string step, YouTubeClients c)
    {
        Report.Observe(s, step, "rate_limit_headers", c.Headers.Headers.Count == 0 ? "none seen" : string.Join(", ", c.Headers.Headers));
        Report.Observe(s, step, "http_statuses", string.Join(",", c.Headers.Statuses));
    }

    /// <summary>A deliberately invalid token must give a stable code and no token in the message; the session request is refused, no video is created.</summary>
    public async Task RejectsABadTokenAsync(LiveScenario s)
    {
        using var c = Build(BadToken, tinyVideo: true);
        var result = await c.Publisher.PublishAsync(Content(), s.Token);

        Assert.False(result.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorCode));
        Assert.DoesNotContain(BadToken, result.ErrorDescription ?? string.Empty, StringComparison.Ordinal);
        Report.ObserveFailure(s, YouTubeSteps.BadToken, "bad_token_upload", result.ErrorCode, result.ErrorDescription);
        s.Note("token_not_in_message=true");
    }
}

/// <summary>A local stand-in for the YouTube Data API: the adapter's own assumption of the wire shape (from its fake-handler tests), not a recording of the service.</summary>
internal sealed class YouTubeFakeApi
{
    public const string Host = "youtube.invalid";

    private readonly object _gate = new();
    private readonly Dictionary<string, bool> _videos = [];
    private int _next;

    public YouTubeFakeApi()
    {
        Handler = new FakeHttpMessageHandler(Respond);
    }

    public FakeHttpMessageHandler Handler { get; }

    /// <summary>Uploads whose privacy status was not private (must stay empty).</summary>
    public List<string> PublicAttempts { get; } = [];

    /// <summary>Videos created and not deleted.</summary>
    public int LiveVideos { get { lock (_gate) return _videos.Count(v => !v.Value); } }

    /// <summary>Videos ever created.</summary>
    public int Created { get { lock (_gate) return _videos.Count; } }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        if (uri.Host != Host) return HttpResponses.Json(HttpStatusCode.NotFound, "{}");
        if (request.Headers.Authorization is { } auth && auth.Parameter != LiveSuite.FakeKey)
        {
            return HttpResponses.Json(HttpStatusCode.Unauthorized, """{"error":{"code":401,"message":"Invalid Credentials","errors":[{"reason":"authError"}]}}""");
        }

        if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/upload/youtube/v3/videos")
        {
            using var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var privacy = json.RootElement.GetProperty("status").GetProperty("privacyStatus").GetString();
            if (privacy != "private")
            {
                lock (_gate) PublicAttempts.Add(privacy ?? "none");
                return HttpResponses.Json(HttpStatusCode.BadRequest, """{"error":{"code":400,"message":"The dry run refuses a non-private upload"}}""");
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Location = new Uri($"https://{Host}/upload/youtube/v3/videos?uploadType=resumable&upload_id=dry");
            return response;
        }

        if (request.Method == HttpMethod.Put && uri.AbsolutePath == "/upload/youtube/v3/videos")
        {
            string id;
            lock (_gate)
            {
                id = $"dryVid{++_next:D4}x";
                _videos[id] = false;
            }

            return HttpResponses.Json(HttpStatusCode.OK, $$$"""{"id":"{{{id}}}","kind":"youtube#video"}""");
        }

        if (uri.AbsolutePath == "/youtube/v3/videos")
        {
            var id = System.Web.HttpUtility.ParseQueryString(uri.Query)["id"] ?? string.Empty;
            lock (_gate)
            {
                var exists = _videos.TryGetValue(id, out var deleted) && !deleted;
                if (request.Method == HttpMethod.Delete)
                {
                    if (!exists) return HttpResponses.Json(HttpStatusCode.NotFound, """{"error":{"code":404,"message":"Video not found","errors":[{"reason":"videoNotFound"}]}}""");
                    _videos[id] = true;
                    return HttpResponses.Status(HttpStatusCode.NoContent);
                }

                return HttpResponses.Json(HttpStatusCode.OK, exists
                    ? """{"items":[{"status":{"uploadStatus":"uploaded"}}]}"""
                    : """{"items":[]}""");
            }
        }

        return HttpResponses.Json(HttpStatusCode.NotFound, "{}");
    }
}
