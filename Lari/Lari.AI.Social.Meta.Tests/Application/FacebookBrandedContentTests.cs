using System.Net;
using System.Text;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

/// <summary>
/// Branded content and the AI label per format. The field names are those of Meta's public Page
/// documentation as read for this task (photo <c>sponsor_id</c>, Reel <c>is_ai_generated</c>); no field is documented for
/// the other combinations, which therefore fail. Eligibility is to be confirmed in the live run.
/// </summary>
public sealed class FacebookBrandedContentTests
{
    private const string Sponsor = "100000000000042";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FacebookHarness Feed(bool publicUrl = true)
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"x_1","post_id":"x_2"}"""));
        harness.Storage.Add("img-1", "image/png", [1, 2, 3]);
        harness.Storage.PublicUrl = publicUrl ? "https://cdn.example.com/a" : null;
        return harness;
    }

    private static Lari.AI.Social.Domain.PublishableContent Photo(params (string Key, string Value)[] extra)
        => FacebookHarness.Content("c", ["img-1"], "idem-1", [("facebook.format", "photo"), .. extra]);

    [Fact]
    public async Task Branded_OnAPhotoByUrl_SendsSponsorId()
    {
        var harness = Feed();

        var result = await harness.Adapter.PublishAsync(Photo(("facebook.branded_sponsor_id", Sponsor)), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal(Sponsor, FacebookHarness.Json(Assert.Single(harness.Requests)).GetProperty("sponsor_id").GetString());
    }

    [Fact]
    public async Task Branded_OnABinaryPhoto_SendsSponsorIdAsAFormField()
    {
        var harness = Feed(publicUrl: false);

        var result = await harness.Adapter.PublishAsync(Photo(("facebook.branded_sponsor_id", Sponsor)), Ct);

        Assert.True(result.IsSuccess);
        var body = Encoding.Latin1.GetString(Assert.Single(harness.Requests).BodyBytes);
        Assert.Contains("name=sponsor_id", body, StringComparison.Ordinal);
        Assert.Contains(Sponsor, body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("link")]
    [InlineData("reel")]
    public async Task Branded_FormatWithoutAField_FailsWithoutARequest(string format)
    {
        var harness = Feed();
        harness.Storage.Add("vid-1", "video/mp4", [1, 2]);
        var metadata = new List<(string, string)>
        {
            ("facebook.format", format), ("facebook.branded_sponsor_id", Sponsor),
        };
        if (format == "link")
        {
            metadata.Add(("facebook.link", "https://example.com/a"));
        }

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("c", format == "reel" ? ["vid-1"] : null, "idem-1", [.. metadata]), Ct);

        Assert.Equal("facebook_branded_content_not_supported", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Branded_WithoutAFormat_IsATextPost_AndFails()
    {
        var harness = Feed();

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("c", null, "idem-1", ("facebook.branded_sponsor_id", Sponsor)), Ct);

        Assert.Equal("facebook_branded_content_not_supported", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task AiLabel_OnAReel_SendsTheFlagOnFinish()
    {
        var server = new FacebookReelServer();
        var harness = new FacebookHarness(server.Respond);
        harness.Storage.Add("vid-1", "video/mp4", [1, 2]);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "c", ["vid-1"], "idem-1", ("facebook.format", "reel"), ("facebook.is_ai_generated", "true")),
            Ct);

        Assert.True(result.IsSuccess);
        Assert.True(FacebookHarness.Json(harness.Requests[^1]).GetProperty("is_ai_generated").GetBoolean());
    }

    [Theory]
    [InlineData("text")]
    [InlineData("link")]
    [InlineData("photo")]
    public async Task AiLabel_FormatWithoutAField_Fails(string format)
    {
        var harness = Feed();
        var metadata = new List<(string, string)> { ("facebook.format", format), ("facebook.is_ai_generated", "true") };
        if (format == "link")
        {
            metadata.Add(("facebook.link", "https://example.com/a"));
        }

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("c", format == "photo" ? ["img-1"] : null, "idem-1", [.. metadata]), Ct);

        Assert.Equal("facebook_ai_label_not_supported", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Theory]
    [InlineData("text")]
    [InlineData("photo")]
    public async Task AiLabel_False_SendsNothing(string format)
    {
        var harness = Feed();

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "c", format == "photo" ? ["img-1"] : null, "idem-1",
                ("facebook.format", format), ("facebook.is_ai_generated", "false")),
            Ct);

        Assert.True(result.IsSuccess);
        var body = FacebookHarness.Json(Assert.Single(harness.Requests));
        Assert.False(body.TryGetProperty("is_ai_generated", out _));
        Assert.False(body.TryGetProperty("sponsor_id", out _));
    }

    [Fact]
    public async Task Reel_AiLabel_BodyUnchanged()
    {
        var server = new FacebookReelServer();
        var harness = new FacebookHarness(server.Respond);
        harness.Storage.Add("vid-1", "video/mp4", [1, 2]);

        await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "My reel", ["vid-1"], "idem-1",
                ("facebook.format", "reel"), ("facebook.title", "T"), ("facebook.is_ai_generated", "false")),
            Ct);

        var finish = harness.Requests[^1].Body;
        Assert.Equal(
            $$$"""{"upload_phase":"finish","video_id":"{{{FacebookReelServer.VideoId}}}","video_state":"PUBLISHED","description":"My reel","title":"T","is_ai_generated":false,"access_token":"{{{FacebookHarness.Token}}}"}""",
            finish);
    }

    [Fact]
    public async Task Branded_InvalidId_FailsInTheValidator_WithoutARequest()
    {
        var harness = Feed();

        var result = await harness.Adapter.PublishAsync(Photo(("facebook.branded_sponsor_id", "abc")), Ct);

        Assert.Equal("invalid_facebook_branded_sponsor_id", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task NoBrandedNoAi_BodiesAreUnchanged()
    {
        var harness = Feed();

        await harness.Adapter.PublishAsync(Photo(), Ct);
        await harness.Adapter.PublishAsync(FacebookHarness.Content("Hello", null, "idem-2"), Ct);

        Assert.Equal(
            $$$"""{"url":"https://cdn.example.com/a","published":true,"access_token":"{{{FacebookHarness.Token}}}","caption":"c"}""",
            harness.Requests[0].Body);
        Assert.Equal(
            $$$"""{"message":"Hello","published":true,"access_token":"{{{FacebookHarness.Token}}}"}""",
            harness.Requests[1].Body);
    }

    [Fact]
    public async Task Branded_PermissionError_MapsToFacebookPermissionMissing()
    {
        var harness = new FacebookHarness(_ => HttpResponses.Json(
            HttpStatusCode.BadRequest,
            """{"error":{"message":"Page not eligible for branded content","type":"OAuthException","code":200,"fbtrace_id":"a"}}"""));
        harness.Storage.Add("img-1", "image/png", [1]);

        var result = await harness.Adapter.PublishAsync(Photo(("facebook.branded_sponsor_id", Sponsor)), Ct);

        Assert.Equal("facebook_permission_missing", result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task Branded_And_Schedule_Combine_OnAPhoto()
    {
        var harness = Feed();

        await harness.Adapter.PublishAsync(
            Photo(("facebook.branded_sponsor_id", Sponsor), ("facebook.scheduled_publish_at", "2099-01-01T00:00:00Z")), Ct);

        var body = FacebookHarness.Json(Assert.Single(harness.Requests));
        Assert.Equal(Sponsor, body.GetProperty("sponsor_id").GetString());
        Assert.False(body.GetProperty("published").GetBoolean());
    }
}
