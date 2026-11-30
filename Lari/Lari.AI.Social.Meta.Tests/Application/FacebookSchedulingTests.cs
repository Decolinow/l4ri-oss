using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

/// <summary>
/// Native scheduling of text, link, photo and Reel posts. The wire shape (<c>published=false</c> with
/// <c>scheduled_publish_time</c> in Unix seconds; <c>video_state=SCHEDULED</c> on the Reel finish) is pinned here from
/// the code and the status adapter; whether Graph accepts it is to be confirmed in the live run.
/// </summary>
public sealed class FacebookSchedulingTests
{
    private static readonly DateTimeOffset Future = new(2099, 5, 1, 12, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset OtherFuture = new(2098, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Iso(DateTimeOffset value) => value.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task Schedule_OnText_SendsPublishedFalseAndScheduledPublishTime()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_100"}"""));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Later", null, "idem-1", ("facebook.scheduled_publish_at", Iso(Future))), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("page-1_100", result.ExternalPostId);
        var body = FacebookHarness.Json(Assert.Single(harness.Requests));
        Assert.False(body.GetProperty("published").GetBoolean());
        Assert.Equal(Future.ToUnixTimeSeconds(), body.GetProperty("scheduled_publish_time").GetInt64());
        Assert.Equal("Later", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Schedule_OnLink_SendsPublishedFalseAndScheduledPublishTime()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_200"}"""));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "Look", null, "idem-1",
                ("facebook.format", "link"), ("facebook.link", "https://example.com/a"),
                ("facebook.scheduled_publish_at", Iso(Future))),
            Ct);

        Assert.True(result.IsSuccess);
        var request = Assert.Single(harness.Requests);
        Assert.Equal("/v27.0/100000000000001/feed", request.Uri!.AbsolutePath);
        var body = FacebookHarness.Json(request);
        Assert.False(body.GetProperty("published").GetBoolean());
        Assert.Equal(Future.ToUnixTimeSeconds(), body.GetProperty("scheduled_publish_time").GetInt64());
        Assert.Equal("https://example.com/a", body.GetProperty("link").GetString());
    }

    [Fact]
    public async Task Schedule_OnPhoto_SendsPublishedFalseAndScheduledPublishTime()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"photo-9","post_id":"page-1_300"}"""));
        harness.Storage.Add("img-1", "image/jpeg", [1, 2, 3]);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "A photo", ["img-1"], "idem-1",
                ("facebook.format", "photo"), ("facebook.scheduled_publish_at", Iso(Future))),
            Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("page-1_300", result.ExternalPostId);
        var request = Assert.Single(harness.Requests);
        Assert.Equal("/v27.0/100000000000001/photos", request.Uri!.AbsolutePath);
        var body = FacebookHarness.Json(request);
        Assert.False(body.GetProperty("published").GetBoolean());
        Assert.Equal(Future.ToUnixTimeSeconds(), body.GetProperty("scheduled_publish_time").GetInt64());
        Assert.Equal("https://cdn.example.com/signed/asset", body.GetProperty("url").GetString());
    }

    [Fact]
    public async Task Schedule_OnReel_SendsScheduledVideoStateOnFinish()
    {
        var server = new FacebookReelServer();
        var harness = new FacebookHarness(server.Respond);
        harness.Storage.Add("vid-1", "video/mp4", [10, 20, 30]);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "My reel", ["vid-1"], "idem-1",
                ("facebook.format", "reel"), ("facebook.scheduled_publish_at", Iso(Future))),
            Ct);

        Assert.True(result.IsSuccess);
        var start = FacebookHarness.Json(harness.Requests[0]);
        Assert.Equal("start", start.GetProperty("upload_phase").GetString());
        Assert.False(start.TryGetProperty("video_state", out _));
        Assert.False(start.TryGetProperty("scheduled_publish_time", out _));
        var finish = FacebookHarness.Json(harness.Requests[^1]);
        Assert.Equal("finish", finish.GetProperty("upload_phase").GetString());
        Assert.Equal("SCHEDULED", finish.GetProperty("video_state").GetString());
        Assert.Equal(Future.ToUnixTimeSeconds(), finish.GetProperty("scheduled_publish_time").GetInt64());
    }

    [Fact]
    public async Task Schedule_FromScheduledFor_SendsTheSameBody()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_100"}"""));
        var content = FacebookHarness.Content("Later") with { ScheduledFor = Future };

        var result = await harness.Adapter.PublishAsync(content, Ct);

        Assert.True(result.IsSuccess);
        var body = FacebookHarness.Json(Assert.Single(harness.Requests));
        Assert.False(body.GetProperty("published").GetBoolean());
        Assert.Equal(Future.ToUnixTimeSeconds(), body.GetProperty("scheduled_publish_time").GetInt64());
    }

    [Fact]
    public async Task Schedule_MetadataWinsOverScheduledFor()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_100"}"""));
        var content = FacebookHarness.Content("Later", null, "idem-1", ("facebook.scheduled_publish_at", Iso(Future)))
            with { ScheduledFor = OtherFuture };

        await harness.Adapter.PublishAsync(content, Ct);

        var body = FacebookHarness.Json(Assert.Single(harness.Requests));
        Assert.Equal(Future.ToUnixTimeSeconds(), body.GetProperty("scheduled_publish_time").GetInt64());
    }

    [Theory]
    [InlineData("2000-01-01T00:00:00Z")]
    public async Task Schedule_InThePast_FailsWithoutARequest(string instant)
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Late", null, "idem-1", ("facebook.scheduled_publish_at", instant)), Ct);

        Assert.False(result.IsSuccess);
        Assert.Equal("facebook_schedule_in_past", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Schedule_ScheduledForInThePast_FailsWithoutARequest()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));
        var content = FacebookHarness.Content("Late") with { ScheduledFor = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero) };

        var result = await harness.Adapter.PublishAsync(content, Ct);

        Assert.Equal("facebook_schedule_in_past", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Schedule_EqualToNow_IsNotInTheFuture()
    {
        var now = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var handler = new FakeHttpMessageHandler(_ => FacebookHarness.Ok("""{"id":"x"}"""));
        var client = new MetaGraphApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Options.Create(new MetaOptions { AccessToken = FacebookHarness.Token, PageId = "100000000000001" }),
            timeProvider: new FixedTimeProvider(now));
        var adapter = new MetaContentPublishingAdapter(client);

        var atNow = await adapter.PublishAsync(
            FacebookHarness.Content("t", null, "idem-1", ("facebook.scheduled_publish_at", Iso(now))), Ct);
        var after = await adapter.PublishAsync(
            FacebookHarness.Content("t", null, "idem-2", ("facebook.scheduled_publish_at", Iso(now.AddSeconds(1)))), Ct);

        Assert.Equal("facebook_schedule_in_past", atNow.ErrorCode);
        Assert.True(after.IsSuccess);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Schedule_WithUnpublishedMode_Fails()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));

        var viaMetadata = await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "x", null, "idem-1",
                ("facebook.publish_mode", "unpublished"), ("facebook.scheduled_publish_at", Iso(Future))),
            Ct);
        var viaScheduledFor = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("x", null, "idem-2", ("facebook.publish_mode", "unpublished")) with { ScheduledFor = Future },
            Ct);

        Assert.Equal("facebook_schedule_conflicts_with_unpublished", viaMetadata.ErrorCode);
        Assert.Equal("facebook_schedule_conflicts_with_unpublished", viaScheduledFor.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Schedule_NotAnInstant_FailsInTheValidatorWithoutARequest()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("x", null, "idem-1", ("facebook.scheduled_publish_at", "next tuesday")), Ct);

        Assert.Equal("invalid_facebook_scheduled_publish_at", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public void Validator_ScheduledPublishAt_AcceptsIso8601_AndRejectsOtherValues()
    {
        Dictionary<string, string> Meta(string value) => new() { ["facebook.scheduled_publish_at"] = value };

        Assert.True(FacebookMetadataValidator.Instance.Validate(Meta(Iso(Future))).IsValid);
        Assert.True(FacebookMetadataValidator.Instance.Validate(Meta("2099-05-01T12:30:00+02:00")).IsValid);
        var invalid = FacebookMetadataValidator.Instance.Validate(Meta("tomorrow"));
        Assert.Equal("invalid_facebook_scheduled_publish_at", invalid.First!.Code);
        Assert.Equal("facebook.scheduled_publish_at", invalid.First.Key);
        Assert.Equal(
            "invalid_facebook_scheduled_publish_at",
            FacebookMetadataValidator.Instance.Validate(Meta("   ")).First?.Code);
    }

    [Fact]
    public async Task Schedule_GraphRejection_IsMappedAndRedacted()
    {
        var token = FacebookHarness.Token;
        var harness = new FacebookHarness(_ => HttpResponses.Json(
            HttpStatusCode.BadRequest,
            $$$"""{"error":{"message":"Invalid scheduled_publish_time {{{token}}}","type":"OAuthException","code":1609005,"fbtrace_id":"abc"}}"""));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("x", null, "idem-1", ("facebook.scheduled_publish_at", Iso(Future))), Ct);

        Assert.False(result.IsSuccess);
        Assert.False(result.Retryable);
        Assert.DoesNotContain(token, result.ErrorDescription);
        Assert.DoesNotContain(token, result.ErrorCode);
    }

    [Fact]
    public async Task Schedule_ThenStatus_ReportsTheScheduledPost()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_100"}"""));
        var published = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Later", null, "idem-1", ("facebook.scheduled_publish_at", Iso(Future))), Ct);
        var statusHandler = new FakeHttpMessageHandler(_ => FacebookHarness.Ok(
            $$$"""{"id":"page-1_100","is_published":false,"scheduled_publish_time":{{{Future.ToUnixTimeSeconds()}}}}"""));
        var statusAdapter = new MetaPublishingStatusAdapter(
            new HttpClient(statusHandler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Options.Create(new MetaOptions { AccessToken = FacebookHarness.Token }));

        var snapshot = await statusAdapter.GetStatusAsync(new PublishingStatusRequest("facebook", published.ExternalPostId!), Ct);

        Assert.Equal(PublishingRemoteStatus.Processing, snapshot.Status);
        Assert.Equal("scheduled", snapshot.ErrorCode);
    }

    [Fact]
    public async Task Schedule_ThenStatus_ForAScheduledReel_IsProcessing()
    {
        var server = new FacebookReelServer();
        var harness = new FacebookHarness(server.Respond);
        harness.Storage.Add("vid-1", "video/mp4", [10, 20, 30]);
        var published = await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "Reel", ["vid-1"], "idem-1",
                ("facebook.format", "reel"), ("facebook.scheduled_publish_at", Iso(Future))),
            Ct);
        // The exact publishing_phase value of a scheduled Reel is to be confirmed in the live run: any phase that is
        // not complete keeps the existing mapping to Processing.
        var statusHandler = new FakeHttpMessageHandler(_ => FacebookHarness.Ok(
            """{"id":"video-777","status":{"video_status":"ready","publishing_phase":{"status":"not_started"}}}"""));
        var statusAdapter = new MetaPublishingStatusAdapter(
            new HttpClient(statusHandler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Options.Create(new MetaOptions { AccessToken = FacebookHarness.Token }));

        var snapshot = await statusAdapter.GetStatusAsync(
            new PublishingStatusRequest(
                "facebook", published.ExternalPostId!, new Dictionary<string, string> { ["facebook.format"] = "reel" }),
            Ct);

        Assert.Equal(PublishingRemoteStatus.Processing, snapshot.Status);
    }

    [Fact]
    public async Task NoSchedule_BodiesAreUnchanged()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_100"}"""));

        await harness.Adapter.PublishAsync(FacebookHarness.Content("Now"), Ct);

        var body = FacebookHarness.Json(Assert.Single(harness.Requests));
        Assert.True(body.GetProperty("published").GetBoolean());
        Assert.False(body.TryGetProperty("scheduled_publish_time", out _));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
