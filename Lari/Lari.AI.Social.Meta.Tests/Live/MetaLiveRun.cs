using System.Globalization;
using Lari.AI.LiveSuites;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Social.Ports;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Ports;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Live;

/// <summary>Step names of the Facebook Page live suite.</summary>
internal static class MetaSteps
{
    public const string UnpublishedText = "unpublished-text";
    public const string UnpublishedLink = "unpublished-link";
    public const string UnpublishedPhoto = "unpublished-photo";
    public const string ScheduledText = "scheduled-text";
    public const string ScheduledPhoto = "scheduled-photo";
    public const string ScheduledReel = "scheduled-reel";
    public const string DeleteScheduled = "delete-scheduled";
    public const string DeleteReel = "delete-reel";
    public const string BinaryPhoto = "binary-photo";
    public const string BrandedContent = "branded-content";
    public const string AiLabel = "ai-label";
    public const string ReelDraft = "reel-draft";
    public const string BadToken = "bad-token";

    public static readonly string[] All =
    [
        UnpublishedText, UnpublishedLink, UnpublishedPhoto, ScheduledText, ScheduledPhoto, ScheduledReel, DeleteScheduled,
        DeleteReel, BinaryPhoto, BrandedContent, AiLabel, ReelDraft, BadToken
    ];

    /// <summary>Steps that create nothing: <c>readonly</c> selects only these.</summary>
    public static readonly string[] Free = [BadToken];
}

/// <summary>The clients of one built container: the adapter, the status adapter and the delete client.</summary>
internal sealed class MetaClients(ServiceProvider provider) : IDisposable
{
    public ServiceProvider Provider { get; } = provider;

    public MetaContentPublishingAdapter Publisher { get; } = provider.GetServices<IContentPublishingAdapter>().OfType<MetaContentPublishingAdapter>().Single();
    public MetaPublishingStatusAdapter Status { get; } = provider.GetRequiredService<MetaPublishingStatusAdapter>();
    public IFacebookPostDeleteClient Delete { get; } = provider.GetRequiredService<IFacebookPostDeleteClient>();

    public void Dispose() => Provider.Dispose();
}

/// <summary>
/// The configuration and shared state of one run of the Facebook Page live suite. It never publishes to the Page: every post
/// is unpublished (<c>published=false</c>), scheduled far ahead, or a Reel draft, and each one is deleted at the end of its
/// scenario, with its own deadline, through the adapter's <see cref="IFacebookPostDeleteClient"/>. Scheduled steps run only
/// after the delete route has been proven in the same run on an unpublished post, so a scheduled post that could not be removed
/// cannot be created blindly. Provider facts that are not established (scheduled photo and Reel parameters, the Reel delete
/// route, the error for an object that is already gone, the binary upload, branded content, the AI label) are recorded in the
/// result report, not asserted.
/// </summary>
internal sealed class MetaLiveRun
{
    public const string DryBaseUrl = "https://" + MetaFakeGraph.GraphHost;
    public const string TenantId = "live-test";
    public const string BadToken = "invalid-token-not-real-0123456789";
    public const int DefaultMaxActions = 60;

    private static readonly Lazy<MetaLiveRun> SharedRun = new(() => Create(Environment.GetEnvironmentVariable));
    private Task<bool>? _deleteProbe;

    private MetaLiveRun(LiveSuite suite, MetaFakeGraph? fake)
    {
        Suite = suite;
        Fake = fake;
        Budget = new LiveActionBudget(suite, DefaultMaxActions);
        Report = new LiveReport(suite);
    }

    /// <summary>The run configured from the process environment, created once so the guards span every scenario.</summary>
    public static MetaLiveRun Shared => SharedRun.Value;

    public LiveSuite Suite { get; }

    public LiveActionBudget Budget { get; }

    public LiveReport Report { get; }

    /// <summary>The fake Graph of the dry run; null in a live run.</summary>
    public MetaFakeGraph? Fake { get; }

    public static MetaLiveRun Create(Func<string, string?> env)
    {
        var suite = LiveSuite.Create(
            "meta", env, MetaSteps.All, MetaSteps.Free,
            dryDefaults: new Dictionary<string, string>
            {
                ["PAGE_ID"] = MetaFakeGraph.PageId,
                ["IMAGE_URL"] = "https://images.invalid/l4ri-test.png",
                ["SPONSOR_ID"] = "100000000000002",
                ["VIDEO_FILE"] = "dry-run-in-memory"
            },
            secretSuffixes: ["API_KEY", "PAGE_ID", "SPONSOR_ID"]);
        return new MetaLiveRun(suite, suite.DryRun ? new MetaFakeGraph() : null);
    }

    /// <summary>Starts a scenario: skips the test unless the gate lets it run. Builds nothing.</summary>
    public static MetaLiveRun Begin(string step, params string[] required)
    {
        var run = Shared;
        LiveXunit.Begin(run.Suite, step, 0m, ["PAGE_ID", .. required]);
        return run;
    }

    /// <summary>Builds the dependency injection container of the Facebook module over the live or the fake upstream.</summary>
    public MetaClients Build(IObjectStorage? storage = null, string? token = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Modules:meta:ApiBaseUrl"] = Suite.BaseUrl("https://graph.facebook.com", DryBaseUrl),
            ["Modules:meta:AccessToken"] = token ?? Suite.ApiKey,
            ["Modules:meta:PageId"] = Suite.Variable("PAGE_ID"),
            ["Modules:meta:RequestTimeoutSeconds"] = "30",
        };
        if (Suite.Variable("API_VERSION") is { } version) values["Modules:meta:ApiVersion"] = version;
        if (Suite.DryRun)
        {
            values["Modules:meta:ReelUploadBaseUrl"] = "https://" + MetaFakeGraph.UploadHost;
            values["Modules:meta:ReelPollIntervalSeconds"] = "0";
            values["Modules:meta:ReelPollAttempts"] = "3";
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddMeta(configuration);
        if (storage is not null) services.AddSingleton<IStorageUsageResolver>(new LiveStorageResolver(storage));
        services.RouteLiveHttp(Suite, () => Fake!.Handler, Budget);
        return new MetaClients(services.BuildServiceProvider());
    }

    /// <summary>The 3-minute schedule attempt can publish within minutes if Graph accepts it, so it needs <c>LARI_TEST_LIVE_META_ALLOW_PUBLIC_POST=1</c> (satisfied in the dry run).</summary>
    public static bool TooSoonAttemptAllowed(LiveSuite suite) => LivePublicPost.Allowed(suite);

    private static string Guid() => System.Guid.NewGuid().ToString("N");

    private static string Caption() => $"l4ri live contract check {Guid()}";

    private static PublishableContent Content(
        string format, string? mediaKey = null, params (string Key, string Value)[] metadata)
    {
        var values = new Dictionary<string, string> { ["facebook.format"] = format };
        foreach (var (key, value) in metadata) values[key] = value;
        return new PublishableContent(
            "facebook", Caption(), mediaKey is null ? [] : [mediaKey], PlatformMetadata: values,
            IdempotencyKey: $"l4ri-live-{Guid()}", TenantId: TenantId);
    }

    private static (string, string) Unpublished => ("facebook.publish_mode", "unpublished");

    private static (string, string) At(TimeSpan lead)
        => ("facebook.scheduled_publish_at", DateTimeOffset.UtcNow.Add(lead).ToString("O", CultureInfo.InvariantCulture));

    /// <summary>How far ahead a scheduled post is placed (<c>LARI_TEST_LIVE_META_SCHEDULE_HOURS</c>, default 72).</summary>
    private TimeSpan ScheduleLead
        => TimeSpan.FromHours(double.TryParse(Suite.Variable("SCHEDULE_HOURS"), NumberStyles.Float, CultureInfo.InvariantCulture, out var h) && h >= 1 ? h : 72);

    private LiveMediaStorage ImageStorage(bool withPublicUrl)
        => LiveMediaStorage.FromBytes("live-image", "image/png", LiveMediaStorage.TinyPng(), withPublicUrl ? Suite.Variable("IMAGE_URL") : null);

    private LiveMediaStorage VideoStorage()
        => Suite.DryRun
            ? LiveMediaStorage.FromBytes("live-video", "video/mp4", LiveMediaStorage.TinyMp4())
            : LiveMediaStorage.FromFile("live-video", "video/mp4", Suite.Variable("VIDEO_FILE")!);

    private static int next;

    private string Placeholder() => $"<facebook-object-{Interlocked.Increment(ref next)}>";

    /// <summary>Registers the deletion of a created object and records what Graph answers to it.</summary>
    private Tracked Track(LiveScenario s, LiveCleanup cleanup, MetaClients c, string step, PublishResult published, PublishableContent content)
    {
        var tracked = new Tracked();
        if (!published.IsSuccess) return tracked;
        var id = published.ExternalPostId!;
        cleanup.Add(Placeholder(), async ct =>
        {
            if (tracked.Deleted) return true;
            var result = await c.Delete.DeletePostAsync(new FacebookPostDeleteRequest(id, TenantId, content.PlatformMetadata), ct);
            Report.Observe(s, step, "cleanup_delete", $"{result.Status}{(result.ErrorCode is null ? string.Empty : "; code=" + result.ErrorCode)}");
            return result.IsGone;
        });
        return tracked;
    }

    /// <summary>Set when a scenario deleted the object itself, so the cleanup has nothing left to do.</summary>
    private sealed class Tracked
    {
        public bool Deleted { get; set; }
    }

    private void ObservePublish(LiveScenario s, string step, string what, PublishResult r)
    {
        if (r.IsSuccess) Report.Observe(s, step, what, $"accepted; id_length={r.ExternalPostId!.Length}");
        else Report.ObserveFailure(s, step, what, r.ErrorCode, r.ErrorDescription);
    }

    private async Task<PublishingStatusSnapshot> ReadAsync(MetaClients c, string id, PublishableContent content, CancellationToken token)
        => await c.Status.GetStatusAsync(new PublishingStatusRequest("facebook", id, content.PlatformMetadata, TenantId), token);

    private async Task WithCleanupAsync(LiveScenario s, Func<LiveCleanup, Task> body)
    {
        var cleanup = new LiveCleanup(Budget);
        try
        {
            await body(cleanup);
        }
        finally
        {
            var leftovers = await cleanup.RunAsync(Suite);
            s.Note(leftovers.Count == 0 ? "cleanup=complete" : $"cleanup=INCOMPLETE leftovers={leftovers.Count}");
            if (leftovers.Count > 0)
            {
                throw new LiveScenarioException(
                    $"{leftovers.Count} object(s) of this scenario could not be deleted ({string.Join(", ", leftovers)}). "
                    + "Delete them from the test Page by hand: a scheduled post would otherwise publish at its scheduled time.");
            }
        }
    }

    /// <summary>Publishes unpublished text, reads it, publishes again with the same key (observation), and deletes both.</summary>
    public Task UnpublishedPostAsync(LiveScenario s, string step, string format)
        => WithCleanupAsync(s, async cleanup =>
        {
            using var c = Build(format == "photo" ? ImageStorage(true) : null);
            var content = format switch
            {
                "link" => Content("link", null, Unpublished, ("facebook.link", "https://example.com/l4ri-live-contract-check")),
                "photo" => Content("photo", "live-image", Unpublished),
                _ => Content("text", null, Unpublished)
            };

            var first = await c.Publisher.PublishAsync(content, s.Token);
            Track(s, cleanup, c, step, first, content);
            Assert.True(first.IsSuccess, $"The unpublished {format} post was refused: {first.ErrorCode}.");
            Assert.False(string.IsNullOrWhiteSpace(first.ExternalPostId));
            Report.Observe(s, step, "publish", $"accepted; id_length={first.ExternalPostId!.Length}");

            var status = await ReadAsync(c, first.ExternalPostId!, content, s.Token);
            Assert.NotEqual(PublishingRemoteStatus.Published, status.Status);
            Report.Observe(s, step, "status", $"{status.Status}; code={status.ErrorCode ?? "none"}");

            // The adapters send no idempotency header and the post is unpublished, so a second publish with the same key may
            // create a second object: this is an observation of the live service, never an assertion.
            var second = await c.Publisher.PublishAsync(content, s.Token);
            Track(s, cleanup, c, step, second, content);
            Report.Observe(s, step, "same_key_second_publish",
                !second.IsSuccess ? $"refused; code={second.ErrorCode}"
                : second.ExternalPostId == first.ExternalPostId ? "same post id (deduplicated)" : "different post id (duplicate created)");
        });

    /// <summary>Proves, once per run, that an unpublished post can be created and deleted through the adapter.</summary>
    private Task<bool> EnsureDeleteRouteAsync(LiveScenario s)
        => _deleteProbe ??= ProbeAsync(s);

    private async Task<bool> ProbeAsync(LiveScenario s)
    {
        using var c = Build();
        var content = Content("text", null, Unpublished);
        var published = await c.Publisher.PublishAsync(content, s.Token);
        if (!published.IsSuccess)
        {
            Report.ObserveFailure(s, "delete-probe", "publish", published.ErrorCode, published.ErrorDescription);
            return false;
        }

        var deleted = await DeleteWithOwnDeadlineAsync(c, published.ExternalPostId!, content);
        Report.Observe(s, "delete-probe", "delete", $"{deleted.Status}{(deleted.ErrorCode is null ? string.Empty : "; code=" + deleted.ErrorCode)}");
        return deleted.IsGone;
    }

    private async Task<FacebookPostDeleteResult> DeleteWithOwnDeadlineAsync(MetaClients c, string id, PublishableContent content)
    {
        using var exempt = Budget.Exempt();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        return await c.Delete.DeletePostAsync(new FacebookPostDeleteRequest(id, TenantId, content.PlatformMetadata), limit.Token);
    }

    private async Task RequireDeleteRouteAsync(LiveScenario s)
    {
        if (!await EnsureDeleteRouteAsync(s))
        {
            throw new LiveScenarioException(
                "The delete route was not proven on an unpublished post, so no scheduled object was created (it could not be removed).");
        }
    }

    /// <summary>Schedules a text post far ahead, reads it, tries out-of-window instants, and deletes it.</summary>
    public async Task ScheduledTextAsync(LiveScenario s)
    {
        const string step = MetaSteps.ScheduledText;
        await RequireDeleteRouteAsync(s);
        await WithCleanupAsync(s, async cleanup =>
        {
            using var c = Build();
            var content = Content("text", null, At(ScheduleLead));
            var published = await c.Publisher.PublishAsync(content, s.Token);
            Track(s, cleanup, c, step, published, content);
            ObservePublish(s, step, "schedule_in_window", published);
            if (published.IsSuccess)
            {
                var status = await ReadAsync(c, published.ExternalPostId!, content, s.Token);
                Report.Observe(s, step, "status", $"{status.Status}; code={status.ErrorCode ?? "none"}");
            }

            // Out-of-window instants: Graph's answer is the finding (minimum lead and maximum horizon). The far instant is safe
            // (a post 400 days ahead cannot go public by accident). The near instant (3 minutes) would publish within minutes if
            // Graph accepted it and the delete then failed, so it is tried only with the public-post confirmation and an
            // accepted post is deleted at once, not in the final cleanup.
            foreach (var (label, lead) in new[] { ("too_soon_3_minutes", TimeSpan.FromMinutes(3)), ("too_far_400_days", TimeSpan.FromDays(400)) })
            {
                if (lead < TimeSpan.FromHours(1) && !TooSoonAttemptAllowed(Suite))
                {
                    Report.Observe(s, step, label, $"not attempted: Graph might accept it and the post would publish in minutes; set {LivePublicPost.Variable(Suite)}=1 to try it");
                    continue;
                }

                var outside = Content("text", null, At(lead));
                var result = await c.Publisher.PublishAsync(outside, s.Token);
                var tracked = Track(s, cleanup, c, step, result, outside);
                ObservePublish(s, step, label, result);
                if (!result.IsSuccess) continue;
                var removed = await DeleteWithOwnDeadlineAsync(c, result.ExternalPostId!, outside);
                tracked.Deleted = removed.IsGone;
                Report.Observe(s, step, label + "_deleted_at_once", $"{removed.Status}{(removed.ErrorCode is null ? string.Empty : "; code=" + removed.ErrorCode)}");
            }
        });
    }

    /// <summary>Schedules a photo (public URL when one is configured, otherwise a binary upload) and deletes it.</summary>
    public async Task ScheduledPhotoAsync(LiveScenario s)
    {
        const string step = MetaSteps.ScheduledPhoto;
        await RequireDeleteRouteAsync(s);
        await WithCleanupAsync(s, async cleanup =>
        {
            var withUrl = Suite.Variable("IMAGE_URL") is not null;
            using var c = Build(ImageStorage(withUrl));
            var content = Content("photo", "live-image", At(ScheduleLead));
            var published = await c.Publisher.PublishAsync(content, s.Token);
            Track(s, cleanup, c, step, published, content);
            Report.Observe(s, step, "mode", withUrl ? "public url" : "binary upload");
            ObservePublish(s, step, "schedule_photo", published);
            if (published.IsSuccess)
            {
                var status = await ReadAsync(c, published.ExternalPostId!, content, s.Token);
                Report.Observe(s, step, "status", $"{status.Status}; code={status.ErrorCode ?? "none"}");
            }
        });
    }

    /// <summary>Schedules a Reel (<c>video_state=SCHEDULED</c> on finish) and deletes it by its video id.</summary>
    public async Task ScheduledReelAsync(LiveScenario s)
    {
        const string step = MetaSteps.ScheduledReel;
        await RequireDeleteRouteAsync(s);
        await WithCleanupAsync(s, async cleanup =>
        {
            using var c = Build(VideoStorage());
            var content = Content("reel", "live-video", At(ScheduleLead));
            var published = await c.Publisher.PublishAsync(content, s.Token);
            Track(s, cleanup, c, step, published, content);
            ObservePublish(s, step, "schedule_reel", published);
            if (published.IsSuccess)
            {
                var status = await ReadAsync(c, published.ExternalPostId!, content, s.Token);
                Report.Observe(s, step, "status", $"{status.Status}; code={status.ErrorCode ?? "none"}");
            }
        });
    }

    /// <summary>Deletes a scheduled post explicitly, then deletes it again and reads it: what Graph answers for an object that is gone.</summary>
    public async Task DeleteScheduledAsync(LiveScenario s)
    {
        const string step = MetaSteps.DeleteScheduled;
        await RequireDeleteRouteAsync(s);
        await WithCleanupAsync(s, async cleanup =>
        {
            using var c = Build();
            var content = Content("text", null, At(ScheduleLead));
            var published = await c.Publisher.PublishAsync(content, s.Token);
            var tracked = Track(s, cleanup, c, step, published, content);
            ObservePublish(s, step, "schedule", published);
            if (!published.IsSuccess) return;

            var first = await DeleteWithOwnDeadlineAsync(c, published.ExternalPostId!, content);
            tracked.Deleted = first.IsGone;
            Assert.True(first.IsGone, $"The scheduled post could not be deleted: {first.ErrorCode}.");
            Report.Observe(s, step, "delete_scheduled", first.Status.ToString());
            var second = await DeleteWithOwnDeadlineAsync(c, published.ExternalPostId!, content);
            Report.Observe(s, step, "delete_again", $"{second.Status}; code={second.ErrorCode ?? "none"}; message={second.ErrorDescription?.Length ?? 0} chars");
            var status = await ReadAsync(c, published.ExternalPostId!, content, s.Token);
            Report.Observe(s, step, "status_after_delete", $"{status.Status}; code={status.ErrorCode ?? "none"}");
        });
    }

    /// <summary>Creates a Reel draft, deletes it by its video id, then deletes it again: the Reel delete route and the already-gone answer.</summary>
    public async Task DeleteReelAsync(LiveScenario s)
    {
        const string step = MetaSteps.DeleteReel;
        await WithCleanupAsync(s, async cleanup =>
        {
            using var c = Build(VideoStorage());
            var content = Content("reel", "live-video", Unpublished);
            var published = await c.Publisher.PublishAsync(content, s.Token);
            var tracked = Track(s, cleanup, c, step, published, content);
            ObservePublish(s, step, "reel_draft", published);
            if (!published.IsSuccess) return;

            var first = await DeleteWithOwnDeadlineAsync(c, published.ExternalPostId!, content);
            tracked.Deleted = first.IsGone;
            Report.Observe(s, step, "delete_reel_video_id", $"{first.Status}; code={first.ErrorCode ?? "none"}");
            var second = await DeleteWithOwnDeadlineAsync(c, published.ExternalPostId!, content);
            Report.Observe(s, step, "delete_reel_again", $"{second.Status}; code={second.ErrorCode ?? "none"}");
        });
    }

    /// <summary>Uploads an unpublished photo as multipart (no public URL) and records what Graph accepted.</summary>
    public Task BinaryPhotoAsync(LiveScenario s)
        => WithCleanupAsync(s, async cleanup =>
        {
            const string step = MetaSteps.BinaryPhoto;
            using var c = Build(ImageStorage(false));
            var content = Content("photo", "live-image", Unpublished);
            var published = await c.Publisher.PublishAsync(content, s.Token);
            Track(s, cleanup, c, step, published, content);
            Report.Observe(s, step, "adapter_mode", "binary upload (the storage has no public URL; token sent as the Authorization header)");
            ObservePublish(s, step, "multipart_source_upload", published);
            if (published.IsSuccess)
            {
                var status = await ReadAsync(c, published.ExternalPostId!, content, s.Token);
                Report.Observe(s, step, "status", $"{status.Status}; code={status.ErrorCode ?? "none"}");
            }
        });

    /// <summary>
    /// Branded content: the formats without a documented field are refused locally with no request (asserted); an unpublished
    /// photo with the sponsor id is sent and Graph's answer, eligibility included, is recorded.
    /// </summary>
    public Task BrandedContentAsync(LiveScenario s)
        => WithCleanupAsync(s, async cleanup =>
        {
            const string step = MetaSteps.BrandedContent;
            var sponsor = Suite.Variable("SPONSOR_ID")!;
            using var c = Build(ImageStorage(true));
            var before = Budget.Requests;
            foreach (var format in new[] { "text", "link" })
            {
                var content = format == "link"
                    ? Content("link", null, Unpublished, ("facebook.link", "https://example.com/l4ri-live-contract-check"), ("facebook.branded_sponsor_id", sponsor))
                    : Content("text", null, Unpublished, ("facebook.branded_sponsor_id", sponsor));
                var refused = await c.Publisher.PublishAsync(content, s.Token);
                Assert.Equal(FacebookErrorCodes.BrandedContentNotSupported, refused.ErrorCode);
            }

            Assert.Equal(before, Budget.Requests);
            Report.Observe(s, step, "text_and_link", "refused locally with facebook_branded_content_not_supported, no request");

            var photo = Content("photo", "live-image", Unpublished, ("facebook.branded_sponsor_id", sponsor));
            var published = await c.Publisher.PublishAsync(photo, s.Token);
            Track(s, cleanup, c, step, published, photo);
            ObservePublish(s, step, "photo_sponsor_id", published);
            Report.Observe(s, step, "reel", "no documented field: refused locally (see the adapter table)");
        });

    /// <summary>The AI label: text, link and photo are refused locally (asserted, no request); a Reel draft carries it and the answer is recorded.</summary>
    public Task AiLabelAsync(LiveScenario s)
        => WithCleanupAsync(s, async cleanup =>
        {
            const string step = MetaSteps.AiLabel;
            var ai = ("facebook.is_ai_generated", "true");
            using var c = Build(ImageStorage(true));
            var before = Budget.Requests;
            foreach (var content in new[]
            {
                Content("text", null, Unpublished, ai),
                Content("link", null, Unpublished, ("facebook.link", "https://example.com/l4ri-live-contract-check"), ai),
                Content("photo", "live-image", Unpublished, ai)
            })
            {
                var refused = await c.Publisher.PublishAsync(content, s.Token);
                Assert.Equal(FacebookErrorCodes.AiLabelNotSupported, refused.ErrorCode);
            }

            Assert.Equal(before, Budget.Requests);
            Report.Observe(s, step, "text_link_photo", "refused locally with facebook_ai_label_not_supported, no request");

            if (Suite.Variable("VIDEO_FILE") is null)
            {
                Report.Observe(s, step, "reel", "not run: LARI_TEST_LIVE_META_VIDEO_FILE is not set");
                return;
            }

            using var reels = Build(VideoStorage());
            var reel = Content("reel", "live-video", Unpublished, ai);
            var published = await reels.Publisher.PublishAsync(reel, s.Token);
            Track(s, cleanup, reels, step, published, reel);
            ObservePublish(s, step, "reel_is_ai_generated", published);
        });

    /// <summary>Creates a Reel draft (start, upload, poll, finish with <c>DRAFT</c>), reads it, and deletes it.</summary>
    public Task ReelDraftAsync(LiveScenario s)
        => WithCleanupAsync(s, async cleanup =>
        {
            const string step = MetaSteps.ReelDraft;
            using var c = Build(VideoStorage());
            var content = Content("reel", "live-video", Unpublished);
            var published = await c.Publisher.PublishAsync(content, s.Token);
            Track(s, cleanup, c, step, published, content);
            ObservePublish(s, step, "reel_draft_flow", published);
            if (!published.IsSuccess) return;

            var status = await ReadAsync(c, published.ExternalPostId!, content, s.Token);
            Assert.NotEqual(PublishingRemoteStatus.Published, status.Status);
            Report.Observe(s, step, "reel_status", $"{status.Status}; code={status.ErrorCode ?? "none"}");
            Report.Observe(s, step, "draft_publishable_later", "not provoked: publishing a draft is not attempted by this suite");
        });

    /// <summary>A deliberately invalid token must give a stable code and no token in the message; the numeric Graph code is recorded.</summary>
    public async Task RejectsABadTokenAsync(LiveScenario s)
    {
        using var c = Build(null, BadToken);
        var content = Content("text", null, Unpublished);
        var result = await c.Publisher.PublishAsync(content, s.Token);

        Assert.False(result.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorCode));
        Assert.DoesNotContain(BadToken, result.ErrorDescription ?? string.Empty, StringComparison.Ordinal);
        Report.ObserveFailure(s, MetaSteps.BadToken, "bad_token_publish", result.ErrorCode, result.ErrorDescription);
        Report.Observe(s, MetaSteps.BadToken, "mapped_to_facebook_token_invalid", (result.ErrorCode == FacebookErrorCodes.TokenInvalid).ToString());
        s.Note("token_not_in_message=true");
    }
}
