using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Infrastructure;

/// <summary>Status reconciliation of Facebook posts and Reels, chosen by <c>facebook.format</c>.</summary>
public sealed class FacebookStatusAdapterTests
{
    private const string Token = "status-token-456";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (MetaPublishingStatusAdapter Adapter, FakeHttpMessageHandler Handler) Create(
        HttpStatusCode status, string body, MetaOptions? options = null)
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Json(status, body));
        var adapter = new MetaPublishingStatusAdapter(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Options.Create(options ?? new MetaOptions { AccessToken = Token }));
        return (adapter, handler);
    }

    private static PublishingStatusRequest Request(string id = "obj-1", string? format = null)
        => new("facebook", id, format is null ? null : new Dictionary<string, string> { ["facebook.format"] = format });

    [Theory]
    [InlineData(null)]
    [InlineData("text")]
    [InlineData("link")]
    [InlineData("photo")]
    public async Task PostFormats_ReadThePostFields(string? format)
    {
        var (adapter, handler) = Create(HttpStatusCode.OK, """{"id":"page_1","is_published":true,"permalink_url":"https://www.facebook.com/page/posts/1"}""");

        var snapshot = await adapter.GetStatusAsync(Request("page_1", format), Ct);

        Assert.Equal(PublishingRemoteStatus.Published, snapshot.Status);
        Assert.Equal("https://www.facebook.com/page/posts/1", snapshot.PermalinkUrl);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/v27.0/page_1", request.Uri!.AbsolutePath);
        Assert.Equal("?fields=id,is_published,permalink_url,scheduled_publish_time", request.Uri.Query);
        Assert.Equal("Bearer " + Token, request.Header("Authorization"));
        Assert.DoesNotContain(Token, request.Uri.ToString());
    }

    [Fact]
    public async Task APost_NotPublishedAndNotScheduled_IsProcessing()
    {
        var (adapter, _) = Create(HttpStatusCode.OK, """{"id":"page_1","is_published":false}""");

        var snapshot = await adapter.GetStatusAsync(Request("page_1"), Ct);

        Assert.Equal(PublishingRemoteStatus.Processing, snapshot.Status);
        Assert.Equal("processing", snapshot.ErrorCode);
    }

    [Theory]
    [InlineData("""{"id":"page_1","is_published":false,"scheduled_publish_time":1893456000}""")]
    [InlineData("""{"id":"page_1","is_published":false,"scheduled_publish_time":"2030-01-01T00:00:00+0000"}""")]
    public async Task APost_Scheduled_IsProcessingWithTheScheduledCode(string body)
    {
        var (adapter, _) = Create(HttpStatusCode.OK, body);

        var snapshot = await adapter.GetStatusAsync(Request("page_1"), Ct);

        Assert.Equal(PublishingRemoteStatus.Processing, snapshot.Status);
        Assert.Equal("scheduled", snapshot.ErrorCode);
        Assert.Contains("2030-01-01", snapshot.ErrorDescription);
    }

    [Fact]
    public async Task APost_WithAZeroScheduledTime_IsNotScheduled()
    {
        var (adapter, _) = Create(HttpStatusCode.OK, """{"id":"p","is_published":false,"scheduled_publish_time":0}""");

        var snapshot = await adapter.GetStatusAsync(Request("p"), Ct);

        Assert.Equal("processing", snapshot.ErrorCode);
    }

    [Fact]
    public async Task AReel_ReadsOnlyTheStatusField_AndHasNoPermalink()
    {
        var (adapter, handler) = Create(HttpStatusCode.OK, """{"id":"video-1","status":{"video_status":"ready"}}""");

        var snapshot = await adapter.GetStatusAsync(Request("video-1", "reel"), Ct);

        Assert.Equal(PublishingRemoteStatus.Published, snapshot.Status);
        Assert.Null(snapshot.PermalinkUrl);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/v27.0/video-1", request.Uri!.AbsolutePath);
        Assert.Equal("?fields=status", request.Uri.Query);
    }

    [Theory]
    [InlineData("upload_in_progress")]
    [InlineData("upload_complete")]
    [InlineData("processing")]
    public async Task AReel_StillReceivingOrProcessing_IsProcessing(string videoStatus)
    {
        var (adapter, _) = Create(HttpStatusCode.OK, $$$"""{"status":{"video_status":"{{{videoStatus}}}"}}""");

        var snapshot = await adapter.GetStatusAsync(Request("video-1", "reel"), Ct);

        Assert.Equal(PublishingRemoteStatus.Processing, snapshot.Status);
        Assert.Equal("processing", snapshot.ErrorCode);
    }

    [Fact]
    public async Task AReel_InError_IsFailedWithTheProcessingCode()
    {
        var (adapter, _) = Create(HttpStatusCode.OK, """{"status":{"video_status":"error"}}""");

        var snapshot = await adapter.GetStatusAsync(Request("video-1", "reel"), Ct);

        Assert.Equal(PublishingRemoteStatus.Failed, snapshot.Status);
        Assert.Equal("facebook_processing_failed", snapshot.ErrorCode);
    }

    [Fact]
    public async Task AReel_Expired_IsFailedWithTheUploadCode()
    {
        var (adapter, _) = Create(HttpStatusCode.OK, """{"status":{"video_status":"expired"}}""");

        var snapshot = await adapter.GetStatusAsync(Request("video-1", "reel"), Ct);

        Assert.Equal(PublishingRemoteStatus.Failed, snapshot.Status);
        Assert.Equal("facebook_upload_failed", snapshot.ErrorCode);
    }

    [Fact]
    public async Task AReel_ReadyButNotPublishedYet_IsProcessing()
    {
        var (adapter, _) = Create(HttpStatusCode.OK, """{"status":{"video_status":"ready","publishing_phase":{"status":"not_started"}}}""");

        var snapshot = await adapter.GetStatusAsync(Request("video-1", "reel"), Ct);

        Assert.Equal(PublishingRemoteStatus.Processing, snapshot.Status);
        Assert.Equal("not_published", snapshot.ErrorCode);
    }

    [Fact]
    public async Task AReel_ReadyAndPublishingComplete_IsPublished()
    {
        var (adapter, _) = Create(HttpStatusCode.OK, """{"status":{"video_status":"ready","publishing_phase":{"status":"complete"}}}""");

        var snapshot = await adapter.GetStatusAsync(Request("video-1", "reel"), Ct);

        Assert.Equal(PublishingRemoteStatus.Published, snapshot.Status);
    }

    [Theory]
    [InlineData("""{"id":"video-1"}""")]
    [InlineData("""{"status":{}}""")]
    public async Task AReel_WithoutAStatus_IsUnknown(string body)
    {
        var (adapter, _) = Create(HttpStatusCode.OK, body);

        var snapshot = await adapter.GetStatusAsync(Request("video-1", "reel"), Ct);

        Assert.Equal(PublishingRemoteStatus.Unknown, snapshot.Status);
        Assert.Equal("invalid_provider_response", snapshot.ErrorCode);
    }

    [Fact]
    public async Task ANotFound_IsNotFound()
    {
        var (adapter, _) = Create(HttpStatusCode.NotFound, "{}");

        var snapshot = await adapter.GetStatusAsync(Request(), Ct);

        Assert.Equal(PublishingRemoteStatus.NotFound, snapshot.Status);
    }

    [Theory]
    [InlineData(190, "facebook_token_invalid")]
    [InlineData(10, "facebook_permission_missing")]
    public async Task ARejectedCredential_IsFailedWithAStableCode(int graphCode, string expected)
    {
        var (adapter, _) = Create(HttpStatusCode.BadRequest, $$$"""{"error":{"message":"No","code":{{{graphCode}}}}}""");

        var snapshot = await adapter.GetStatusAsync(Request(), Ct);

        Assert.Equal(PublishingRemoteStatus.Failed, snapshot.Status);
        Assert.Equal(expected, snapshot.ErrorCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "401")]
    [InlineData(HttpStatusCode.Forbidden, "403")]
    public async Task AnAuthStatus_IsUnknownWithTheStatusCode(HttpStatusCode status, string expected)
    {
        var (adapter, _) = Create(status, "");

        var snapshot = await adapter.GetStatusAsync(Request(), Ct);

        Assert.Equal(PublishingRemoteStatus.Unknown, snapshot.Status);
        Assert.Equal(expected, snapshot.ErrorCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "401")]
    [InlineData(HttpStatusCode.Forbidden, "403")]
    public async Task AnAuthStatusWithAGraphErrorBody_IsStillUnknownWithTheStatusCode(HttpStatusCode status, string expected)
    {
        var (adapter, _) = Create(status, """{"error":{"message":"Expired","code":190}}""");

        var snapshot = await adapter.GetStatusAsync(Request(), Ct);

        Assert.Equal(PublishingRemoteStatus.Unknown, snapshot.Status);
        Assert.Equal(expected, snapshot.ErrorCode);
    }

    [Fact]
    public async Task ARateLimit_IsUnknown_NotFailed()
    {
        var (adapter, _) = Create(HttpStatusCode.BadRequest, """{"error":{"message":"Slow down","code":613}}""");

        var snapshot = await adapter.GetStatusAsync(Request(), Ct);

        Assert.Equal(PublishingRemoteStatus.Unknown, snapshot.Status);
        Assert.Equal("facebook_rate_limited", snapshot.ErrorCode);
    }

    [Fact]
    public async Task AnUnknownError_IsUnknownWithTheHttpStatusAndBoundedRawText()
    {
        var (adapter, _) = Create(HttpStatusCode.InternalServerError, new string('z', 20_000));

        var snapshot = await adapter.GetStatusAsync(Request(), Ct);

        Assert.Equal(PublishingRemoteStatus.Unknown, snapshot.Status);
        Assert.Equal("500", snapshot.ErrorCode);
        Assert.Equal(1_000, snapshot.ErrorDescription!.Length);
    }

    [Fact]
    public async Task TheToken_NeverAppearsInAStatusFailure()
    {
        var (adapter, _) = Create(HttpStatusCode.BadRequest, $$$"""{"error":{"message":"bad access_token={{{Token}}}","code":190}}""");

        var snapshot = await adapter.GetStatusAsync(Request(), Ct);

        Assert.DoesNotContain(Token, snapshot.ErrorDescription);
    }

    [Fact]
    public async Task AnInvalidFormat_IsUnknownAndMakesNoRequest()
    {
        var (adapter, handler) = Create(HttpStatusCode.OK, "{}");

        var snapshot = await adapter.GetStatusAsync(Request("p", "story"), Ct);

        Assert.Equal(PublishingRemoteStatus.Unknown, snapshot.Status);
        Assert.Equal("invalid_facebook_format", snapshot.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task AConfiguredApiVersion_IsUsed_AndAnInvalidOneIsUnknown()
    {
        var (adapter, handler) = Create(HttpStatusCode.OK, """{"is_published":true}""", new MetaOptions { AccessToken = Token, ApiVersion = "25.0" });
        await adapter.GetStatusAsync(Request("p"), Ct);
        Assert.Equal("/v25.0/p", handler.Requests[0].Uri!.AbsolutePath);

        var (bad, badHandler) = Create(HttpStatusCode.OK, "{}", new MetaOptions { AccessToken = Token, ApiVersion = "nope" });
        var snapshot = await bad.GetStatusAsync(Request("p"), Ct);
        Assert.Equal("invalid_api_version", snapshot.ErrorCode);
        Assert.Empty(badHandler.Requests);
    }

    [Fact]
    public async Task AnInvalidJsonBody_IsUnknown()
    {
        var (adapter, _) = Create(HttpStatusCode.OK, "not json");

        var snapshot = await adapter.GetStatusAsync(Request(), Ct);

        Assert.Equal(PublishingRemoteStatus.Unknown, snapshot.Status);
        Assert.Equal("invalid_provider_response", snapshot.ErrorCode);
    }
}
