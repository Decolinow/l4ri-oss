using System.Net;
using System.Text.Json;
using Lari.AI.Social.Domain;
using Lari.AI.Social.YouTube.Configuration;
using Lari.AI.Social.YouTube.Infrastructure;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.YouTube.Tests.Infrastructure;

public sealed class YouTubeDataApiUploadClientTests
{
    private static YouTubeDataApiUploadClient CreateClient(HttpMessageHandler handler, YouTubeOptions? options = null)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://www.googleapis.com") };
        return new YouTubeDataApiUploadClient(httpClient, Options.Create(options ?? new YouTubeOptions { AccessToken = "token-123" }));
    }

    private static PublishableContent CreateContent() => new(
        "youtube",
        "Check this out!\nMore details here.",
        ["content/tenant-a/video-1"],
        PlatformMetadata: new Dictionary<string, string> { [PlatformMetadataKeys.YouTube.MadeForKids] = "false" });

    [Fact]
    public async Task UploadVideoAsync_OnSuccess_InitializesThenUploadsAndReturnsVideoId()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/upload/youtube/v3/videos")
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.Location = new Uri("https://upload.googleapis.com/session/abc");
                return response;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"dQw4w9WgXcQ"}""") };
        });
        var client = CreateClient(handler);

        var result = await client.UploadVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("dQw4w9WgXcQ", result.ExternalPostId);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
        Assert.Equal(HttpMethod.Put, handler.Requests[1].Method);
        Assert.Equal("https://upload.googleapis.com/session/abc", handler.Requests[1].Uri!.ToString());
    }

    [Fact]
    public async Task UploadVideoAsync_SendsTheIdempotencyKeyOnTheSessionInit()
    {
        // A retried init after a lost response must not open a second upload session
        // unnoticed, so the caller's key is sent with the session-initiation request.
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/upload/youtube/v3/videos")
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.Location = new Uri("https://upload.googleapis.com/session/abc");
                return response;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"dQw4w9WgXcQ"}""") };
        });
        var client = CreateClient(handler);

        await client.UploadVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-youtube-1", CancellationToken.None);

        Assert.Equal("idem-youtube-1", handler.Requests[0].Header("Idempotency-Key"));
    }

    [Fact]
    public async Task UploadVideoAsync_WithoutAccessToken_ReturnsNotConfiguredFailureWithoutCallingApi()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = CreateClient(handler, new YouTubeOptions());

        var result = await client.UploadVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("provider_not_configured", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task UploadVideoAsync_WhenInitFails_ReturnsFailureWithoutUploading()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":{"message":"invalid snippet"}}""")
        });
        var client = CreateClient(handler);

        var result = await client.UploadVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(PublishErrorKinds.InvalidRequest, result.ErrorCode);
        Assert.Equal(400, result.HttpStatus);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task UploadVideoAsync_WhenInitHasNoLocationHeader_ReturnsInvalidInitResponseFailure()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = CreateClient(handler);

        var result = await client.UploadVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_init_response", result.ErrorCode);
    }

    [Fact]
    public async Task UploadVideoAsync_WhenUploadFails_ReturnsUploadFailedFailure()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/upload/youtube/v3/videos")
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.Location = new Uri("https://upload.googleapis.com/session/abc");
                return response;
            }

            return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("server error") };
        });
        var client = CreateClient(handler);

        var result = await client.UploadVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("upload_failed", result.ErrorCode);
    }
    private static HttpResponseMessage SessionOrVideo(HttpRequestMessage request)
    {
        if (request.RequestUri!.AbsolutePath == "/upload/youtube/v3/videos")
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Location = new Uri("https://upload.googleapis.com/session/abc");
            return response;
        }

        return HttpResponses.Json(HttpStatusCode.OK, """{"id":"dQw4w9WgXcQ"}""");
    }

    private static PublishableContent ContentWith(params (string Key, string Value)[] extra)
    {
        var metadata = new Dictionary<string, string> { [PlatformMetadataKeys.YouTube.MadeForKids] = "false" };
        foreach (var (key, value) in extra)
        {
            metadata[key] = value;
        }

        return CreateContent() with { PlatformMetadata = metadata };
    }

    private static JsonElement InitBody(FakeHttpMessageHandler handler)
        => JsonDocument.Parse(handler.Requests[0].Body).RootElement.Clone();

    [Fact]
    public async Task UploadVideoAsync_SendsEveryPlatformFieldInTheVideoResource()
    {
        var handler = new FakeHttpMessageHandler(SessionOrVideo);
        var client = CreateClient(handler);
        var content = ContentWith(
            (PlatformMetadataKeys.YouTube.MadeForKids, "true"),
            (PlatformMetadataKeys.YouTube.ContainsSyntheticMedia, "true"),
            (PlatformMetadataKeys.YouTube.PaidPlacement, "true"),
            (PlatformMetadataKeys.YouTube.Title, "An explicit title"),
            (PlatformMetadataKeys.YouTube.CategoryId, "22"),
            (PlatformMetadataKeys.YouTube.Tags, "one, two"),
            (PlatformMetadataKeys.YouTube.PrivacyStatus, "private"),
            (PlatformMetadataKeys.YouTube.PublishAt, "2026-12-01T10:00:00+02:00"));

        var result = await client.UploadVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        var body = InitBody(handler);
        var snippet = body.GetProperty("snippet");
        Assert.Equal("An explicit title", snippet.GetProperty("title").GetString());
        Assert.Equal("22", snippet.GetProperty("categoryId").GetString());
        Assert.Equal(["one", "two"], snippet.GetProperty("tags").EnumerateArray().Select(e => e.GetString()).ToArray());
        var status = body.GetProperty("status");
        Assert.Equal("private", status.GetProperty("privacyStatus").GetString());
        Assert.True(status.GetProperty("selfDeclaredMadeForKids").GetBoolean());
        Assert.True(status.GetProperty("containsSyntheticMedia").GetBoolean());
        Assert.Equal("2026-12-01T08:00:00Z", status.GetProperty("publishAt").GetString());
        Assert.True(body.GetProperty("paidProductPlacementDetails").GetProperty("hasPaidProductPlacement").GetBoolean());
        Assert.Contains("paidProductPlacementDetails", handler.Requests[0].Uri!.Query);
    }

    [Fact]
    public async Task UploadVideoAsync_WithoutMadeForKids_FailsBeforeAnyRequest()
    {
        var handler = new FakeHttpMessageHandler(SessionOrVideo);
        var client = CreateClient(handler);

        var result = await client.UploadVideoAsync(
            new PublishableContent("youtube", "Caption", ["video-1"]), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("missing_made_for_kids", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task UploadVideoAsync_WithAnExplicitTitle_DoesNotDeriveOne()
    {
        var handler = new FakeHttpMessageHandler(SessionOrVideo);
        var client = CreateClient(handler);

        await client.UploadVideoAsync(
            ContentWith((PlatformMetadataKeys.YouTube.Title, "Mine")), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal("Mine", InitBody(handler).GetProperty("snippet").GetProperty("title").GetString());
    }

    [Fact]
    public async Task UploadVideoAsync_WithoutAnExplicitTitle_DerivesOneFromTheCaption()
    {
        var handler = new FakeHttpMessageHandler(SessionOrVideo);
        var client = CreateClient(handler);

        await client.UploadVideoAsync(ContentWith(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal("Check this out!", InitBody(handler).GetProperty("snippet").GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("public")]
    [InlineData("unlisted")]
    public async Task UploadVideoAsync_WithPublishAt_RequiresPrivatePrivacy(string privacy)
    {
        var handler = new FakeHttpMessageHandler(SessionOrVideo);
        var client = CreateClient(handler);

        var result = await client.UploadVideoAsync(
            ContentWith(
                (PlatformMetadataKeys.YouTube.PrivacyStatus, privacy),
                (PlatformMetadataKeys.YouTube.PublishAt, "2026-12-01T10:00:00Z")),
            Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_publish_at", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task UploadVideoAsync_WithPublishAtAndTheDefaultPrivacy_Uploads()
    {
        var handler = new FakeHttpMessageHandler(SessionOrVideo);
        var client = CreateClient(handler);

        var result = await client.UploadVideoAsync(
            ContentWith((PlatformMetadataKeys.YouTube.PublishAt, "2026-12-01T10:00:00Z")),
            Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("2026-12-01T10:00:00Z", InitBody(handler).GetProperty("status").GetProperty("publishAt").GetString());
    }

    [Fact]
    public async Task UploadVideoAsync_WithAnUnknownMetadataKey_StillUploads()
    {
        var handler = new FakeHttpMessageHandler(SessionOrVideo);
        var client = CreateClient(handler);

        var result = await client.UploadVideoAsync(
            ContentWith(("x.future", "1")), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.DoesNotContain("x.future", handler.Requests[0].Body);
    }

    [Fact]
    public async Task UploadVideoAsync_OmitsFieldsThatWereNotProvided()
    {
        var handler = new FakeHttpMessageHandler(SessionOrVideo);
        var client = CreateClient(handler);

        await client.UploadVideoAsync(ContentWith(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        var body = InitBody(handler);
        Assert.False(body.TryGetProperty("paidProductPlacementDetails", out _));
        Assert.DoesNotContain("paidProductPlacementDetails", handler.Requests[0].Uri!.Query);
        var snippet = body.GetProperty("snippet");
        Assert.False(snippet.TryGetProperty("tags", out _));
        Assert.False(snippet.TryGetProperty("categoryId", out _));
        var status = body.GetProperty("status");
        Assert.False(status.TryGetProperty("containsSyntheticMedia", out _));
        Assert.False(status.TryGetProperty("publishAt", out _));
        Assert.Equal("private", status.GetProperty("privacyStatus").GetString());
    }
    private static MemoryStream Video(params byte[] bytes) => new(bytes);

    [Fact]
    public async Task UploadVideoAsync_DeclaresTheLengthAndStreamsTheContent()
    {
        var handler = new FakeHttpMessageHandler(SessionOrVideo);
        var client = CreateClient(handler);

        var result = await client.UploadVideoAsync(CreateContent(), Video(1, 2, 3, 4), 4, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("4", handler.Requests[0].Header("X-Upload-Content-Length"));
        Assert.Equal("video/mp4", handler.Requests[0].Header("X-Upload-Content-Type"));
        Assert.Equal("4", handler.Requests[1].Header("Content-Length"));
        Assert.Equal([1, 2, 3, 4], handler.Requests[1].BodyBytes);
        Assert.Null(handler.Requests[1].Header("Authorization"));
    }
}
