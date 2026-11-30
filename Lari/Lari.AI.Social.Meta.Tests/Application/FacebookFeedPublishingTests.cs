using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Testing.Http;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

/// <summary>Text, link and photo publishing, routed by <c>facebook.format</c>.</summary>
public sealed class FacebookFeedPublishingTests
{
    private static readonly byte[] Bytes = [1, 2, 3];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Text_WithoutAFormat_PostsTheMessageToTheFeed()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_100"}"""));

        var result = await harness.Adapter.PublishAsync(FacebookHarness.Content("Hello"), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("page-1_100", result.ExternalPostId);
        var request = Assert.Single(harness.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/v27.0/100000000000001/feed", request.Uri!.AbsolutePath);
        var body = FacebookHarness.Json(request);
        Assert.Equal("Hello", body.GetProperty("message").GetString());
        Assert.True(body.GetProperty("published").GetBoolean());
        Assert.False(body.TryGetProperty("link", out _));
        Assert.Equal(FacebookHarness.Token, body.GetProperty("access_token").GetString());
    }

    [Fact]
    public async Task Text_WithTheTextFormat_BehavesTheSame()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_100"}"""));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Hello", null, "idem-1", ("facebook.format", "text")), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("/v27.0/100000000000001/feed", harness.Requests[0].Uri!.AbsolutePath);
    }

    [Fact]
    public async Task Text_WithoutACaption_FailsBeforeAnyRequest()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));

        var result = await harness.Adapter.PublishAsync(FacebookHarness.Content("  "), Ct);

        Assert.Equal("empty_caption", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Link_SendsTheLinkAndTheMessageToTheFeed()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_200"}"""));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "Look at this", null, "idem-1",
                ("facebook.format", "link"), ("facebook.link", "https://example.com/offer?id=1")),
            Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("page-1_200", result.ExternalPostId);
        var request = Assert.Single(harness.Requests);
        Assert.Equal("/v27.0/100000000000001/feed", request.Uri!.AbsolutePath);
        var body = FacebookHarness.Json(request);
        Assert.Equal("https://example.com/offer?id=1", body.GetProperty("link").GetString());
        Assert.Equal("Look at this", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Link_WithoutAFormatButWithALink_IsALinkPost()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_200"}"""));

        await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Hi", null, "idem-1", ("facebook.link", "https://example.com/a")), Ct);

        Assert.Equal("https://example.com/a", FacebookHarness.Json(harness.Requests[0]).GetProperty("link").GetString());
    }

    [Fact]
    public async Task Link_WithAnEmptyCaption_StillPublishesTheLink()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_200"}"""));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "", null, "idem-1", ("facebook.format", "link"), ("facebook.link", "https://example.com/a")),
            Ct);

        Assert.True(result.IsSuccess);
        Assert.False(FacebookHarness.Json(harness.Requests[0]).TryGetProperty("message", out _));
    }

    [Fact]
    public async Task Link_WithoutALink_FailsBeforeAnyRequest()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Hi", null, "idem-1", ("facebook.format", "link")), Ct);

        Assert.Equal("facebook_link_required", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Unpublished_SendsPublishedFalse_ForTextAndPhoto()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"x","post_id":"page-1_1"}"""));
        harness.Storage.Add("img-1", "image/png", Bytes);

        await harness.Adapter.PublishAsync(
            FacebookHarness.Content("Draft", null, "idem-1", ("facebook.publish_mode", "unpublished")), Ct);
        await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "Draft", ["img-1"], "idem-2",
                ("facebook.format", "photo"), ("facebook.publish_mode", "unpublished")),
            Ct);

        Assert.False(FacebookHarness.Json(harness.Requests[0]).GetProperty("published").GetBoolean());
        Assert.False(FacebookHarness.Json(harness.Requests[1]).GetProperty("published").GetBoolean());
    }

    [Fact]
    public async Task Photo_PostsThePublicUrlAndTheCaptionToPhotos_AndKeepsThePostId()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"photo-9","post_id":"page-1_300"}"""));
        harness.Storage.Add("img-1", "image/jpeg", Bytes);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("A photo", ["img-1"], "idem-1", ("facebook.format", "photo")), Ct);

        Assert.True(result.IsSuccess);
        Assert.Equal("page-1_300", result.ExternalPostId);
        var request = Assert.Single(harness.Requests);
        Assert.Equal("/v27.0/100000000000001/photos", request.Uri!.AbsolutePath);
        var body = FacebookHarness.Json(request);
        Assert.Equal("https://cdn.example.com/signed/asset", body.GetProperty("url").GetString());
        Assert.Equal("A photo", body.GetProperty("caption").GetString());
        Assert.True(body.GetProperty("published").GetBoolean());
        Assert.Equal(("social-media", FacebookHarness.TenantId), Assert.Single(harness.Resolver.Requests));
    }

    [Fact]
    public async Task Photo_WithoutAPostId_FallsBackToThePhotoId()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"photo-9"}"""));
        harness.Storage.Add("img-1", "image/png", Bytes);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("A photo", ["img-1"], "idem-1", ("facebook.format", "photo")), Ct);

        Assert.Equal("photo-9", result.ExternalPostId);
    }

    [Fact]
    public async Task Photo_WithAResponseWithoutAnyId_FailsAsInvalidResponse()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));
        harness.Storage.Add("img-1", "image/png", Bytes);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("A photo", ["img-1"], "idem-1", ("facebook.format", "photo")), Ct);

        Assert.Equal("invalid_publish_response", result.ErrorCode);
    }

    [Fact]
    public async Task Photo_UrlMode_WithoutAPublicUrl_FailsAsPublicUrlUnsupported_WithoutARequest()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));
        harness.Options.PhotoUploadMode = Lari.AI.Social.Meta.Configuration.FacebookPhotoUploadMode.Url;
        harness.Storage.PublicUrl = null;
        harness.Storage.Add("img-1", "image/png", Bytes);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("A photo", ["img-1"], "idem-1", ("facebook.format", "photo")), Ct);

        Assert.Equal("public_url_unsupported", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Photo_WithAVideoAsset_FailsAsInvalidAsset()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));
        harness.Storage.Add("vid-1", "video/mp4", Bytes);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("A photo", ["vid-1"], "idem-1", ("facebook.format", "photo")), Ct);

        Assert.Equal("invalid_asset", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Photo_WithoutExactlyOneAsset_FailsAsInvalidAsset(int count)
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));
        var keys = Enumerable.Range(0, count).Select(i => $"img-{i}").ToArray();

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("A photo", keys, "idem-1", ("facebook.format", "photo")), Ct);

        Assert.Equal("invalid_asset", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Photo_WithAMissingObject_FailsAsAssetNotFound()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("A photo", ["missing"], "idem-1", ("facebook.format", "photo")), Ct);

        Assert.Equal("asset_not_found", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task Photo_WithoutATenant_FailsBeforeStorageIsTouched()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));
        var content = FacebookHarness.Content("A photo", ["img-1"], "idem-1", ("facebook.format", "photo")) with { TenantId = null };

        var result = await harness.Adapter.PublishAsync(content, Ct);

        Assert.Equal("tenant_required", result.ErrorCode);
        Assert.Empty(harness.Resolver.Requests);
    }

    [Fact]
    public async Task MediaWithAFormatThatCarriesNone_IsNeverDroppedSilently()
    {
        // Regression: media must either be published or the publish must fail; it must never become a text-only post.
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_1"}"""));
        harness.Storage.Add("img-1", "image/png", Bytes);

        foreach (var metadata in new (string, string)[][]
        {
            [],
            [("facebook.format", "text")],
            [("facebook.format", "link"), ("facebook.link", "https://example.com/a")],
        })
        {
            var result = await harness.Adapter.PublishAsync(
                FacebookHarness.Content("Caption", ["img-1"], "idem-1", metadata), Ct);

            Assert.False(result.IsSuccess);
            Assert.Equal("media_not_supported", result.ErrorCode);
        }

        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task ClientCalledDirectly_WithAPhotoAndNoResolvedMedia_FailsAsMediaRequired()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));

        var result = await harness.Client.PublishAsync(
            FacebookHarness.Content("A photo", ["img-1"], "idem-1", ("facebook.format", "photo")), "idem-1", Ct);

        Assert.Equal("media_required", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task InvalidMetadata_FailsBeforeStorageAndNetwork()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));
        harness.Storage.Add("img-1", "image/png", Bytes);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("A photo", ["img-1"], "idem-1", ("facebook.format", "story")), Ct);

        Assert.Equal("invalid_facebook_format", result.ErrorCode);
        Assert.Empty(harness.Resolver.Requests);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task ALinkTogetherWithAPhoto_IsRejected()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));
        harness.Storage.Add("img-1", "image/png", Bytes);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "A photo", ["img-1"], "idem-1", ("facebook.format", "photo"), ("facebook.link", "https://example.com/a")),
            Ct);

        Assert.Equal("facebook_link_not_allowed", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task APhotoWithoutAStorageResolver_FailsExplicitly()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("{}"));
        var adapter = new Meta.Application.MetaContentPublishingAdapter(harness.Client);

        var result = await adapter.PublishAsync(
            FacebookHarness.Content("A photo", ["img-1"], "idem-1", ("facebook.format", "photo")), Ct);

        Assert.Equal("storage_not_configured", result.ErrorCode);
        Assert.Empty(harness.Requests);
    }

    [Fact]
    public async Task KeysOfOtherChannels_DoNotChangeAFacebookPost()
    {
        var harness = new FacebookHarness(_ => FacebookHarness.Ok("""{"id":"page-1_1"}"""));

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content(
                "Hello", null, "idem-1",
                ("instagram.share_to_feed", "true"), ("tiktok.privacy_level", "SELF_ONLY"), ("youtube.title", "t")),
            Ct);

        Assert.True(result.IsSuccess);
        var body = FacebookHarness.Json(Assert.Single(harness.Requests));
        Assert.Equal(["message", "published", "access_token"], body.EnumerateObject().Select(p => p.Name).ToArray());
    }

    [Fact]
    public async Task AnErrorResponse_ReturnsTheStatusAsTheCode_AndNotRetryable()
    {
        var harness = new FacebookHarness(_ => HttpResponses.Json(HttpStatusCode.BadRequest, """{"error":{"message":"Invalid parameter"}}"""));

        var result = await harness.Adapter.PublishAsync(FacebookHarness.Content("Hello"), Ct);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_request", result.ErrorCode);
        Assert.Equal(400, result.HttpStatus);
        Assert.False(result.Retryable);
        Assert.Contains("Invalid parameter", result.ErrorDescription);
    }
}
