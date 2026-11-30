using System.Net;
using System.Text.Json;
using Lari.AI.LiveSuites;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Ports;
using Lari.AI.Social.TikTok.Application;
using Lari.AI.Social.TikTok.Infrastructure;
using Lari.AI.Social.TikTok.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Ports;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.TikTok.Tests.Live;

/// <summary>Step names of the TikTok live suite.</summary>
internal static class TikTokSteps
{
    public const string CreatorInfo = "creator-info";
    public const string InboxUpload = "inbox-upload";
    public const string SameKeyTwice = "same-key-twice";
    public const string DirectPrivate = "direct-private";
    public const string BadToken = "bad-token";

    public static readonly string[] All = [CreatorInfo, InboxUpload, SameKeyTwice, DirectPrivate, BadToken];

    /// <summary>Steps that publish nothing: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [CreatorInfo, BadToken];
}

/// <summary>The clients of one container built for the TikTok suite.</summary>
internal sealed class TikTokClients(ServiceProvider provider, LiveHeaderLog headers) : IDisposable
{
    public ServiceProvider Provider => provider;

    public TikTokContentPublishingAdapter Publisher { get; } = provider.GetServices<IContentPublishingAdapter>().OfType<TikTokContentPublishingAdapter>().Single();

    public ITikTokClient Client { get; } = provider.GetRequiredService<ITikTokClient>();

    public TikTokPublishingStatusAdapter Status { get; } = provider.GetRequiredService<TikTokPublishingStatusAdapter>();

    public LiveHeaderLog Headers { get; } = headers;

    public void Dispose() => provider.Dispose();
}

/// <summary>
/// The configuration and shared state of one run of the TikTok live suite. The default publishing mode is <c>inbox</c>: the
/// video lands as a draft in the creator's inbox and nothing is visible to anyone. The drafts cannot be removed by the API, so
/// each one is reported as a leftover that the operator deletes in the TikTok app (this does not fail the run). Direct posting
/// (<c>direct-private</c>) needs <c>LARI_TEST_LIVE_TIKTOK_ALLOW_DIRECT=1</c> (checked in the test and again in the scenario),
/// always uses the most restrictive privacy level that the creator info offers and refuses to post when only public levels
/// are offered. <c>IdempotencyKeyHonoured</c> is left at its default (false), so a retry is not treated as safe.
/// </summary>
internal sealed class TikTokLiveRun
{
    public const string DryBaseUrl = "https://" + TikTokFakeApi.Host;
    public const string TenantId = "live-test";
    public const string BadToken = "invalid-token-not-real-0123456789";
    public const int DefaultMaxActions = 10;

    /// <summary>Privacy levels from the most to the least restrictive that the suite accepts for a direct post.</summary>
    public static readonly string[] AcceptablePrivacyLevels = ["SELF_ONLY", "MUTUAL_FOLLOW_FRIENDS", "FOLLOWER_OF_CREATOR"];

    private static readonly Lazy<TikTokLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));
    private static int next;

    private TikTokLiveRun(LiveSuite suite, TikTokFakeApi? fake)
    {
        Suite = suite;
        Fake = fake;
        Budget = new LiveActionBudget(suite, DefaultMaxActions);
        Report = new LiveReport(suite);
    }

    public static TikTokLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    public LiveActionBudget Budget { get; }

    public LiveReport Report { get; }

    public TikTokFakeApi? Fake { get; }

    public static TikTokLiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create(
            "tiktok", env, TikTokSteps.All, TikTokSteps.Free,
            dryDefaults: new Dictionary<string, string> { ["OPEN_ID"] = "dry-run-open-id-0001", ["VIDEO_FILE"] = "dry-run-in-memory" },
            secretSuffixes: ["API_KEY", "OPEN_ID"]);
        return new TikTokLiveRun(suite, suite.DryRun ? new TikTokFakeApi() : null);
    }

    public static TikTokLiveRun Begin(string step, params string[] required)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, 0m, ["OPEN_ID", .. required]);
        return run;
    }

    /// <summary>True in the dry run and when the direct-posting confirmation is exactly <c>1</c>.</summary>
    public static bool DirectAllowed(LiveSuite suite) => suite.DryRun || suite.Variable("ALLOW_DIRECT") == "1";

    private LiveMediaStorage VideoStorage(bool tiny = false)
        => Suite.DryRun || tiny
            ? LiveMediaStorage.FromBytes("live-video", "video/mp4", LiveMediaStorage.TinyMp4())
            : LiveMediaStorage.FromFile("live-video", "video/mp4", Suite.Variable("VIDEO_FILE")!);

    /// <summary>Builds the container of the TikTok module over the live or the fake upstream.</summary>
    public TikTokClients Build(string? token = null, bool tinyVideo = false)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Modules:tiktok:ApiBaseUrl"] = Suite.BaseUrl("https://open.tiktokapis.com", DryBaseUrl),
            ["Modules:tiktok:AccessToken"] = token ?? Suite.ApiKey,
            ["Modules:tiktok:OpenId"] = Suite.Variable("OPEN_ID"),
            ["Modules:tiktok:RequestTimeoutSeconds"] = "30",
        }).Build();
        var log = new LiveHeaderLog();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTikTok(configuration);
        services.AddSingleton<IStorageUsageResolver>(new LiveStorageResolver(VideoStorage(tinyVideo)));
        services.AddHttpClient<ITikTokClient, TikTokApiClient>().AddHttpMessageHandler(() => new LiveHeaderProbe(log));
        services.AddHttpClient<TikTokPublishingStatusAdapter>().AddHttpMessageHandler(() => new LiveHeaderProbe(log));
        services.RouteLiveHttp(Suite, () => Fake!.Handler, Budget);
        return new TikTokClients(services.BuildServiceProvider(), log);
    }

    private static PublishableContent Content(string mode, string? privacy = null, string? key = null, bool media = true)
    {
        var metadata = new Dictionary<string, string> { ["tiktok.mode"] = mode };
        if (privacy is not null) metadata["tiktok.privacy_level"] = privacy;
        return new PublishableContent(
            "tiktok", $"l4ri live contract check {Guid.NewGuid():N}", media ? ["live-video"] : [], PlatformMetadata: metadata,
            IdempotencyKey: key ?? $"l4ri-live-{Guid.NewGuid():N}", TenantId: TenantId);
    }

    private void ObservePublish(LiveScenario s, string step, string what, PublishResult r)
    {
        if (r.IsSuccess) Report.Observe(s, step, what, $"accepted; publish_id_length={r.ExternalPostId!.Length}");
        else Report.ObserveFailure(s, step, what, r.ErrorCode, r.ErrorDescription);
    }

    private void ObserveHeaders(LiveScenario s, string step, TikTokClients c)
    {
        Report.Observe(s, step, "rate_limit_headers", c.Headers.Headers.Count == 0 ? "none seen" : string.Join(", ", c.Headers.Headers));
        Report.Observe(s, step, "http_statuses", string.Join(",", c.Headers.Statuses));
    }

    private void Leftover(LiveScenario s, string step, int count, string what)
    {
        for (var i = 0; i < count; i++) Report.Observe(s, step, "leftover", $"<tiktok-{what}-{Interlocked.Increment(ref next)}>: delete it in the TikTok app (no delete API)");
    }

    private async Task<TikTokCreatorInfoView> ObserveCreatorInfoAsync(LiveScenario s, string step, TikTokClients c)
    {
        var info = await c.Client.QueryCreatorInfoAsync(Content("inbox", media: false), s.Token);
        if (info is null)
        {
            Report.Observe(s, step, "creator_info", "unavailable (the query did not complete or was refused)");
            return new([], null);
        }

        Report.Observe(s, step, "privacy_level_options", info.PrivacyLevelOptions.Count == 0 ? "none" : string.Join(",", info.PrivacyLevelOptions));
        Report.Observe(s, step, "max_video_post_duration_sec", info.MaxVideoPostDurationSeconds?.ToString() ?? "not reported");
        Report.Observe(s, step, "comment_duet_stitch_disabled", $"{info.CommentDisabled}/{info.DuetDisabled}/{info.StitchDisabled}");
        Report.Observe(s, step, "unaudited_client_hint",
            info.PrivacyLevelOptions.Count > 0 && info.PrivacyLevelOptions.All(o => o == "SELF_ONLY")
                ? "only SELF_ONLY is offered: consistent with an unaudited client restricted to private posts"
                : "more than SELF_ONLY is offered");
        return new(info.PrivacyLevelOptions, info.MaxVideoPostDurationSeconds);
    }

    private sealed record TikTokCreatorInfoView(IReadOnlyList<string> PrivacyLevels, int? MaxDuration);

    /// <summary>Read-only: asks which privacy levels and limits the creator account allows and records them.</summary>
    public async Task ReadsCreatorInfoAsync(LiveScenario s)
    {
        using var c = Build(tinyVideo: true);
        await ObserveCreatorInfoAsync(s, TikTokSteps.CreatorInfo, c);
        ObserveHeaders(s, TikTokSteps.CreatorInfo, c);
    }

    /// <summary>Uploads one video in inbox mode (a draft in the creator's inbox) and reads the status adapter.</summary>
    public async Task UploadsToTheInboxAsync(LiveScenario s)
    {
        const string step = TikTokSteps.InboxUpload;
        using var c = Build();
        Report.Observe(s, step, "idempotency_key_honoured_option", "false (default; a retry after an unknown outcome is not treated as safe)");
        var published = await c.Publisher.PublishAsync(Content("inbox"), s.Token);
        Assert.True(published.IsSuccess, $"The inbox upload was refused: {published.ErrorCode}.");
        Assert.False(string.IsNullOrWhiteSpace(published.ExternalPostId));
        ObservePublish(s, step, "init_and_upload", published);
        Leftover(s, step, 1, "inbox-draft");

        var status = await c.Status.GetStatusAsync(new PublishingStatusRequest("tiktok", published.ExternalPostId!, null, TenantId), s.Token);
        Report.Observe(s, step, "status", $"{status.Status}; code={status.ErrorCode ?? "none"}; text={Shorten(Suite.Redact(status.ErrorDescription))}");
        ObserveHeaders(s, step, c);
    }

    /// <summary>Two inbox inits with the same key: whether the init endpoint honours the Idempotency-Key header (observation only).</summary>
    public async Task SameKeyTwiceAsync(LiveScenario s)
    {
        const string step = TikTokSteps.SameKeyTwice;
        using var c = Build();
        var content = Content("inbox");
        var first = await c.Publisher.PublishAsync(content, s.Token);
        Assert.True(first.IsSuccess, $"The first inbox upload was refused: {first.ErrorCode}.");
        ObservePublish(s, step, "first_init", first);
        Leftover(s, step, 1, "inbox-draft");

        var second = await c.Publisher.PublishAsync(content, s.Token);
        if (second.IsSuccess) Leftover(s, step, second.ExternalPostId == first.ExternalPostId ? 0 : 1, "inbox-draft");
        Report.Observe(s, step, "same_key_second_init",
            !second.IsSuccess ? $"rejected; code={second.ErrorCode}"
            : second.ExternalPostId == first.ExternalPostId ? "same publish id (the Idempotency-Key header looks honoured)"
            : "different publish id (the header looks ignored)");
        ObserveHeaders(s, step, c);
    }

    /// <summary>
    /// A direct post with the most restrictive privacy level the creator info offers. Needs the direct-posting confirmation;
    /// does nothing (and records why) when only public levels are offered.
    /// </summary>
    public async Task PostsPrivatelyAsync(LiveScenario s)
    {
        const string step = TikTokSteps.DirectPrivate;
        if (!DirectAllowed(Suite)) throw new InvalidOperationException("LARI_TEST_LIVE_TIKTOK_ALLOW_DIRECT=1 is required before a direct post.");
        using var c = Build();
        var info = await ObserveCreatorInfoAsync(s, step, c);
        var level = AcceptablePrivacyLevels.FirstOrDefault(info.PrivacyLevels.Contains);
        if (level is null)
        {
            Report.Observe(s, step, "direct_post", "not sent: the creator account offers no private privacy level (a public post is never made by this suite)");
            return;
        }

        Report.Observe(s, step, "privacy_level_used", level);
        var published = await c.Publisher.PublishAsync(Content("direct", level), s.Token);
        ObservePublish(s, step, "direct_publish", published);
        if (!published.IsSuccess) return;

        Leftover(s, step, 1, "private-post");
        var status = await c.Status.GetStatusAsync(new PublishingStatusRequest("tiktok", published.ExternalPostId!, null, TenantId), s.Token);
        Report.Observe(s, step, "status", $"{status.Status}; code={status.ErrorCode ?? "none"}");
        ObserveHeaders(s, step, c);
    }

    /// <summary>A deliberately invalid token must give a stable code and no token in the message; the init request is refused, nothing is created.</summary>
    public async Task RejectsABadTokenAsync(LiveScenario s)
    {
        using var c = Build(BadToken, tinyVideo: true);
        var result = await c.Publisher.PublishAsync(Content("inbox"), s.Token);

        Assert.False(result.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorCode));
        Assert.DoesNotContain(BadToken, result.ErrorDescription ?? string.Empty, StringComparison.Ordinal);
        Report.ObserveFailure(s, TikTokSteps.BadToken, "bad_token_publish", result.ErrorCode, result.ErrorDescription);
        s.Note("token_not_in_message=true");
    }

    private static string Shorten(string? text)
    {
        var single = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');
        return single.Length <= 120 ? single : single[..120] + "...";
    }
}

/// <summary>A local stand-in for the TikTok Content Posting API: the adapter's own assumption of the wire shape (from its fake-handler tests), not a recording of the service.</summary>
internal sealed class TikTokFakeApi
{
    public const string Host = "open.tiktokapis.invalid";
    public const string UploadHost = "upload.tiktok.invalid";

    private readonly object _gate = new();
    private int _next;

    public TikTokFakeApi()
    {
        Handler = new FakeHttpMessageHandler(Respond);
    }

    public FakeHttpMessageHandler Handler { get; }

    /// <summary>Direct posts the fake saw with a privacy level that is not private (must stay empty).</summary>
    public List<string> PublicAttempts { get; } = [];

    /// <summary>Publishes opened (inbox or direct).</summary>
    public int Inits { get; private set; }

    private HttpResponseMessage Respond(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        if (uri.Host == UploadHost) return HttpResponses.Status(HttpStatusCode.Created);
        if (uri.Host != Host) return HttpResponses.Json(HttpStatusCode.NotFound, "{}");
        if (request.Headers.Authorization?.Parameter != LiveSuite.FakeKey)
        {
            return HttpResponses.Json(HttpStatusCode.Unauthorized, """{"error":{"code":"access_token_invalid","message":"The access token is invalid or not authorized","log_id":"dry"}}""");
        }

        var path = uri.AbsolutePath;
        var body = request.Content is null ? string.Empty : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        switch (path)
        {
            case "/v2/post/publish/creator_info/query/":
                return HttpResponses.Json(HttpStatusCode.OK, """{"data":{"privacy_level_options":["SELF_ONLY","MUTUAL_FOLLOW_FRIENDS","PUBLIC_TO_EVERYONE"],"max_video_post_duration_sec":600,"comment_disabled":false,"duet_disabled":false,"stitch_disabled":false},"error":{"code":"ok","message":"","log_id":"dry"}}""");
            case "/v2/post/publish/inbox/video/init/":
                return Init();
            case "/v2/post/publish/video/init/":
                using (var json = JsonDocument.Parse(body))
                {
                    var privacy = json.RootElement.GetProperty("post_info").GetProperty("privacy_level").GetString();
                    if (privacy is not ("SELF_ONLY" or "MUTUAL_FOLLOW_FRIENDS" or "FOLLOWER_OF_CREATOR"))
                    {
                        lock (_gate) PublicAttempts.Add(privacy ?? "none");
                        return HttpResponses.Json(HttpStatusCode.Forbidden, """{"error":{"code":"unaudited_client_can_only_post_to_private_accounts","message":"The dry run refuses a public post","log_id":"dry"}}""");
                    }
                }

                return Init();
            case "/v2/post/publish/status/fetch/":
                return HttpResponses.Json(HttpStatusCode.OK, """{"data":{"status":"SEND_TO_USER_INBOX"},"error":{"code":"ok","message":"","log_id":"dry"}}""");
            default:
                return HttpResponses.Json(HttpStatusCode.NotFound, "{}");
        }
    }

    private HttpResponseMessage Init()
    {
        int n;
        lock (_gate) { n = ++_next; Inits++; }
        return HttpResponses.Json(HttpStatusCode.OK,
            $$$"""{"data":{"publish_id":"v_pub_file~v2.70000000000000{{{n:D4}}}","upload_url":"https://{{{UploadHost}}}/upload?upload_id={{{n}}}"},"error":{"code":"ok","message":"","log_id":"dry"}}""");
    }
}
