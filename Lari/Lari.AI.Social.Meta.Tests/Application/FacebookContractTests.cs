using System.Net;
using System.Text.Json.Nodes;
using Lari.AI.Social.Domain;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

/// <summary>
/// Contract tests of the Facebook Page adapter against recorded request and response fixtures
/// (<c>Fixtures/facebook</c>). Everything runs through a fake HTTP handler: no network, no real token, deterministic.
/// A change in a field name or in a code mapping fails one of these tests.
/// </summary>
public sealed class FacebookContractTests
{
    private static readonly byte[] Bytes = [1, 2, 3, 4];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => FixtureFile.ReadText($"facebook/{name}");

    private static HttpResponseMessage Respond(string name, HttpStatusCode status = HttpStatusCode.OK)
        => HttpResponses.Json(status, Fixture(name));

    private static void AssertPayload(string fixture, RecordedRequest request)
    {
        var expected = JsonNode.Parse(Fixture(fixture).Replace("__TOKEN__", FacebookHarness.Token))!;
        var actual = JsonNode.Parse(request.Body)!;
        Assert.True(
            JsonNode.DeepEquals(expected, actual),
            $"Payload differs from {fixture}.{Environment.NewLine}Expected: {Redact(expected.ToJsonString())}{Environment.NewLine}Actual: {Redact(actual.ToJsonString())}");
    }

    private static string Redact(string value) => value.Replace(FacebookHarness.Token, "[token]");

    [Fact]
    public async Task Text_PayloadMatchesTheFixture()
    {
        var harness = new FacebookHarness(_ => Respond("response-feed.json"));

        var result = await harness.Adapter.PublishAsync(FacebookHarness.Content("Hello world"), Ct);

        Assert.Equal("page-1_100", result.ExternalPostId);
        AssertPayload("request-feed-text.json", Assert.Single(harness.Requests));
    }

    [Fact]
    public async Task UnpublishedText_PayloadMatchesTheFixture()
    {
        var harness = new FacebookHarness(_ => Respond("response-feed.json"));

        await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Draft text", null, "idem-1", ("facebook.publish_mode", "unpublished")), Ct);

        AssertPayload("request-feed-text-unpublished.json", Assert.Single(harness.Requests));
    }

    [Fact]
    public async Task Link_PayloadMatchesTheFixture()
    {
        var harness = new FacebookHarness(_ => Respond("response-feed.json"));

        await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "Look at this", null, "idem-1", ("facebook.format", "link"), ("facebook.link", "https://example.com/offer")),
            Ct);

        AssertPayload("request-feed-link.json", Assert.Single(harness.Requests));
    }

    [Fact]
    public async Task Photo_PayloadMatchesTheFixture_AndTheResultIsThePostId()
    {
        var harness = new FacebookHarness(_ => Respond("response-photo.json"));
        harness.Storage.Add("img-1", "image/jpeg", Bytes);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("A photo", ["img-1"], "idem-1", ("facebook.format", "photo")), Ct);

        Assert.Equal("page-1_300", result.ExternalPostId);
        AssertPayload("request-photo.json", Assert.Single(harness.Requests));
    }

    private static (FacebookHarness Harness, FacebookReelServer Server) ReelHarness()
    {
        var server = new FacebookReelServer();
        server.Start.Clear();
        server.Start.Enqueue(Respond("response-reel-start.json"));
        server.Upload.Clear();
        server.Upload.Enqueue(Respond("response-success.json"));
        server.Status.Clear();
        server.Status.Enqueue(Respond("status-reel-in-progress.json"));
        server.Status.Enqueue(Respond("status-reel-upload-complete.json"));
        server.Finish.Clear();
        server.Finish.Enqueue(Respond("response-success.json"));
        var harness = new FacebookHarness(server.Respond);
        harness.Storage.Add("vid-1", "video/mp4", Bytes);
        return (harness, server);
    }

    [Fact]
    public async Task Reel_StartAndFinishPayloadsMatchTheFixtures()
    {
        var (harness, server) = ReelHarness();

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "My reel", ["vid-1"], "idem-1",
                ("facebook.format", "reel"), ("facebook.title", "A title"), ("facebook.is_ai_generated", "true")),
            Ct);

        Assert.Equal("video-777", result.ExternalPostId);
        AssertPayload("request-reel-start.json", harness.Requests[0]);
        AssertPayload("request-reel-finish.json", harness.Requests[^1]);
        Assert.Equal(["START", "UPLOAD", "STATUS", "STATUS", "FINISH"], server.Calls.Select(c => c.Split(' ')[0]));
    }

    [Fact]
    public async Task UnpublishedReel_FinishPayloadMatchesTheDraftFixture()
    {
        var (harness, _) = ReelHarness();

        await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "My reel", ["vid-1"], "idem-1", ("facebook.format", "reel"), ("facebook.publish_mode", "unpublished")),
            Ct);

        AssertPayload("request-reel-finish-draft.json", harness.Requests[^1]);
    }

    [Theory]
    [InlineData("error-100.json", "facebook_invalid_parameter", false)]
    [InlineData("error-1363040.json", "facebook_video_spec_unsupported", false)]
    [InlineData("error-1363127.json", "facebook_video_spec_unsupported", false)]
    [InlineData("error-1363128.json", "facebook_video_spec_unsupported", false)]
    [InlineData("error-1363129.json", "facebook_video_spec_unsupported", false)]
    [InlineData("error-190.json", "facebook_token_invalid", false)]
    [InlineData("error-10.json", "facebook_permission_missing", false)]
    [InlineData("error-200.json", "facebook_permission_missing", false)]
    [InlineData("error-4.json", "facebook_rate_limited", true)]
    [InlineData("error-unknown.json", "invalid_request", false)]
    public async Task ErrorFixtures_MapToTheStableCodeAndRetryDecision(string fixture, string code, bool retryable)
    {
        var harness = new FacebookHarness(_ => Respond(fixture, HttpStatusCode.BadRequest));

        var result = await harness.Adapter.PublishAsync(FacebookHarness.Content("Hello"), Ct);

        Assert.False(result.IsSuccess);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(retryable, result.Retryable);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorDescription));
    }

    [Theory]
    [InlineData("error-upload-offset-invalid.json", "facebook_upload_failed", true)]
    [InlineData("error-upload-partial-request.json", "facebook_upload_failed", true)]
    [InlineData("error-upload-processing-failed.json", "facebook_processing_failed", false)]
    public async Task UploadErrorFixtures_MapToTheStableCodeAndRetryDecision(string fixture, string code, bool retryable)
    {
        var (harness, server) = ReelHarness();
        server.Upload.Clear();
        server.Upload.Enqueue(Respond(fixture, HttpStatusCode.BadRequest));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("My reel", ["vid-1"], "idem-1", ("facebook.format", "reel")), Ct);

        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(retryable, result.Retryable);
        Assert.DoesNotContain("FINISH", server.Calls);
    }

    [Theory]
    [InlineData("status-reel-error.json", "facebook_processing_failed")]
    [InlineData("status-reel-expired.json", "facebook_upload_failed")]
    public async Task ReelStatusFixtures_FailPermanentlyAndNeverFinish(string fixture, string code)
    {
        var (harness, server) = ReelHarness();
        server.Status.Clear();
        server.Status.Enqueue(Respond(fixture));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("My reel", ["vid-1"], "idem-1", ("facebook.format", "reel")), Ct);

        Assert.Equal(code, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.DoesNotContain("FINISH", server.Calls);
    }

    [Fact]
    public async Task EveryRequestTargetsOnlyFacebookHosts_AndNoUrlCarriesTheToken()
    {
        var (harness, _) = ReelHarness();
        harness.Storage.Add("img-1", "image/png", Bytes);

        await harness.Adapter.PublishAsync(
            FacebookHarness.Content("My reel", ["vid-1"], "idem-1", ("facebook.format", "reel")), Ct);

        foreach (var request in harness.Requests)
        {
            Assert.True(
                request.Uri!.Host is "graph.facebook.com" or "rupload.facebook.com",
                $"Unexpected host {request.Uri.Host}");
            Assert.DoesNotContain(FacebookHarness.Token, request.Uri.ToString());
        }
    }

    [Theory]
    [InlineData("text")]
    [InlineData("link")]
    [InlineData("")]
    public async Task Regression_MediaIsNeverDroppedSilently(string format)
    {
        var harness = new FacebookHarness(_ => Respond("response-feed.json"));
        harness.Storage.Add("img-1", "image/png", Bytes);
        var metadata = new List<(string, string)>();
        if (format != string.Empty)
        {
            metadata.Add(("facebook.format", format));
        }

        if (format == "link")
        {
            metadata.Add(("facebook.link", "https://example.com/offer"));
        }

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Caption", ["img-1"], "idem-1", metadata.ToArray()), Ct);

        Assert.False(result.IsSuccess);
        Assert.Equal("media_not_supported", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Regression_APhotoRequestAlwaysCarriesTheImageUrl()
    {
        var harness = new FacebookHarness(_ => Respond("response-photo.json"));
        harness.Storage.Add("img-1", "image/png", Bytes);

        await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Caption", ["img-1"], "idem-1", ("facebook.format", "photo")), Ct);

        var body = JsonNode.Parse(Assert.Single(harness.Requests).Body)!;
        Assert.Equal("https://cdn.example.com/signed/asset", (string?)body["url"]);
    }

    [Fact]
    public async Task Instagram_KeysAndTheInstagramAdapter_AreUnaffectedByFacebookKeys()
    {
        // A Facebook adapter must not read Instagram keys: an Instagram-only bag leaves the Facebook payload plain.
        var harness = new FacebookHarness(_ => Respond("response-feed.json"));

        await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "Hello world", null, "idem-1",
                ("instagram.is_ai_generated", "true"), ("instagram.share_to_feed", "true"), ("instagram.sponsor_ids", "1,2,3")),
            Ct);

        AssertPayload("request-feed-text.json", Assert.Single(harness.Requests));
    }
}
