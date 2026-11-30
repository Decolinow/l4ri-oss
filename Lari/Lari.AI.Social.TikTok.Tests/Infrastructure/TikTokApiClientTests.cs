using System.Net;
using System.Text.Json;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.TikTok.Configuration;
using Lari.AI.Social.TikTok.Domain;
using Lari.AI.Social.TikTok.Infrastructure;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.TikTok.Tests.Infrastructure;

public sealed class TikTokApiClientTests
{
    private static TikTokApiClient CreateClient(HttpMessageHandler handler, TikTokOptions? options = null)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://open.tiktokapis.com") };
        return new TikTokApiClient(httpClient, Options.Create(options ?? new TikTokOptions
        {
            AccessToken = "token-123",
            OpenId = "open-1"
        }));
    }

    private static PublishableContent CreateContent(params (string Key, string Value)[] extra)
    {
        var metadata = new Dictionary<string, string>
        {
            [PlatformMetadataKeys.TikTok.Mode] = "direct",
            [PlatformMetadataKeys.TikTok.PrivacyLevel] = "SELF_ONLY"
        };
        foreach (var (key, value) in extra)
        {
            metadata[key] = value;
        }

        return new("tiktok", "Check this out!", ["content/tenant-a/video-1"], PlatformMetadata: metadata);
    }

    private static HttpResponseMessage CreatorInfoOrCreated(HttpRequestMessage request)
        => request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/"
            ? HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("creator-info-success.json"))
            : new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("") };

    private static HttpResponseMessage InitOkOrCreated(HttpRequestMessage request)
        => request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/"
            ? HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("creator-info-success.json"))
            : request.RequestUri!.AbsolutePath.StartsWith("/v2/post/publish/", StringComparison.Ordinal)
            ? HttpResponses.Json(
                HttpStatusCode.OK,
                """{"data":{"publish_id":"pub-1","upload_url":"https://upload.tiktokapis.com/up/1"},"error":{"code":"ok"}}""")
            : HttpResponses.Status(HttpStatusCode.Created);

    [Fact]
    public async Task PublishVideoAsync_SendsTheIdempotencyKeyOnTheInitRequest()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v2/post/publish/video/init/")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"publish_id":"pub-1","upload_url":"https://upload.tiktokapis.com/up/1"},"error":{"code":"ok"}}""")
                };
            }

            return CreatorInfoOrCreated(request);
        });
        var client = CreateClient(handler);

        await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-tiktok-1", CancellationToken.None);

        Assert.Equal("idem-tiktok-1", PublishCalls(handler)[0].Header("Idempotency-Key"));
    }

    [Fact]
    public async Task PublishVideoAsync_OnSuccess_InitializesThenUploadsAndReturnsPublishId()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v2/post/publish/video/init/")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"publish_id":"pub-1","upload_url":"https://upload.tiktokapis.com/up/1"},"error":{"code":"ok"}}""")
                };
            }

            return CreatorInfoOrCreated(request);
        });
        var client = CreateClient(handler);

        var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("pub-1", result.ExternalPostId);
        var calls = PublishCalls(handler);
        Assert.Equal(2, calls.Count);
        Assert.Equal(HttpMethod.Post, calls[0].Method);
        Assert.Equal(HttpMethod.Put, calls[1].Method);
        Assert.Equal("https://upload.tiktokapis.com/up/1", calls[1].Uri!.ToString());
    }

    [Fact]
    public async Task PublishVideoAsync_WithoutAccessToken_ReturnsNotConfiguredFailureWithoutCallingApi()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = CreateClient(handler, new TikTokOptions { OpenId = "open-1" });

        var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("provider_not_configured", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PublishVideoAsync_WhenInitReturnsError_ReturnsFailureWithoutUploading()
    {
        var handler = new FakeHttpMessageHandler(request => request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/"
            ? HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("creator-info-success.json"))
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"error":{"code":"invalid_param","message":"video_size too large"}}""")
            });
        var client = CreateClient(handler);

        var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_param", result.ErrorCode);
        Assert.Contains("video_size too large", result.ErrorDescription);
        Assert.Single(PublishCalls(handler));
    }

    [Fact]
    public async Task PublishVideoAsync_WhenUploadFails_ReturnsUploadFailedFailure()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v2/post/publish/video/init/")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"publish_id":"pub-1","upload_url":"https://upload.tiktokapis.com/up/1"},"error":{"code":"ok"}}""")
                };
            }

            if (request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/")
            {
                return HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("creator-info-success.json"));
            }

            return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("server error") };
        });
        var client = CreateClient(handler);

        var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("upload_failed", result.ErrorCode);
    }

    private static JsonElement InitBody(FakeHttpMessageHandler handler)
        => JsonDocument.Parse(PublishCalls(handler)[0].Body).RootElement.Clone();

    // The creator-info query is a separate request that precedes the init request.
    private static List<RecordedRequest> PublishCalls(FakeHttpMessageHandler handler)
        => handler.Requests.Where(r => r.Uri!.AbsolutePath != "/v2/post/publish/creator_info/query/").ToList();

    [Fact]
    public async Task PublishVideoAsync_SendsEveryPlatformFieldInPostInfo()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler);
        var content = CreateContent(
            (PlatformMetadataKeys.TikTok.DisableComment, "true"),
            (PlatformMetadataKeys.TikTok.DisableDuet, "false"),
            (PlatformMetadataKeys.TikTok.DisableStitch, "true"),
            (PlatformMetadataKeys.TikTok.BrandContent, "true"),
            (PlatformMetadataKeys.TikTok.BrandOrganic, "false"),
            (PlatformMetadataKeys.TikTok.IsAigc, "true"),
            (PlatformMetadataKeys.TikTok.CoverMs, "1500"));

        await client.PublishVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        var postInfo = InitBody(handler).GetProperty("post_info");
        Assert.Equal("SELF_ONLY", postInfo.GetProperty("privacy_level").GetString());
        Assert.Equal("Check this out!", postInfo.GetProperty("title").GetString());
        Assert.True(postInfo.GetProperty("disable_comment").GetBoolean());
        Assert.False(postInfo.GetProperty("disable_duet").GetBoolean());
        Assert.True(postInfo.GetProperty("disable_stitch").GetBoolean());
        Assert.True(postInfo.GetProperty("brand_content_toggle").GetBoolean());
        Assert.False(postInfo.GetProperty("brand_organic_toggle").GetBoolean());
        Assert.True(postInfo.GetProperty("is_aigc").GetBoolean());
        Assert.Equal(1500, postInfo.GetProperty("video_cover_timestamp_ms").GetInt32());
    }

    [Fact]
    public async Task PublishVideoAsync_WithoutPrivacyLevel_FailsBeforeAnyRequest()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler);
        var content = new PublishableContent(
            "tiktok", "Caption", ["video-1"],
            PlatformMetadata: new Dictionary<string, string> { [PlatformMetadataKeys.TikTok.Mode] = "direct" });

        var result = await client.PublishVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("missing_privacy_level", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PublishVideoAsync_WithAnUnknownMetadataKey_StillPublishes()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler);

        var result = await client.PublishVideoAsync(
            CreateContent(("x.future", "1")), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.False(InitBody(handler).GetProperty("post_info").TryGetProperty("x.future", out _));
    }

    [Fact]
    public async Task PublishVideoAsync_OmitsFieldsThatWereNotProvided()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler);

        await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        var postInfo = InitBody(handler).GetProperty("post_info");
        var names = postInfo.EnumerateObject().Select(p => p.Name).Order().ToArray();
        Assert.Equal(["privacy_level", "title"], names);
    }

    private static HttpResponseMessage CreatorInfoOrInit(HttpRequestMessage request)
        => request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/"
            ? HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("creator-info-success.json"))
            : InitOkOrCreated(request);

    [Fact]
    public async Task QueryCreatorInfoAsync_MapsPrivacyOptionsAndMaxDuration()
    {
        var handler = new FakeHttpMessageHandler(CreatorInfoOrInit);
        var client = CreateClient(handler);

        var info = await client.QueryCreatorInfoAsync(CreateContent(), CancellationToken.None);

        Assert.NotNull(info);
        Assert.Equal(["PUBLIC_TO_EVERYONE", "MUTUAL_FOLLOW_FRIENDS", "SELF_ONLY"], info.PrivacyLevelOptions);
        Assert.Equal(180, info.MaxVideoPostDurationSeconds);
        Assert.True(info.CommentDisabled);
        Assert.False(info.DuetDisabled);
        Assert.True(info.StitchDisabled);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("Bearer token-123", request.Header("Authorization"));
    }

    [Fact]
    public async Task QueryCreatorInfoAsync_WhenTheQueryFails_ReturnsNull()
    {
        var handler = new FakeHttpMessageHandler(_ => HttpResponses.Status(HttpStatusCode.InternalServerError));
        var client = CreateClient(handler);

        Assert.Null(await client.QueryCreatorInfoAsync(CreateContent(), CancellationToken.None));
    }

    [Fact]
    public async Task PublishVideoAsync_WithAPrivacyLevelTheCreatorDoesNotAllow_FailsBeforeInit()
    {
        var handler = new FakeHttpMessageHandler(CreatorInfoOrInit);
        var client = CreateClient(handler);
        var content = CreateContent();
        content = content with
        {
            PlatformMetadata = new Dictionary<string, string>
            {
                [PlatformMetadataKeys.TikTok.Mode] = "direct",
                [PlatformMetadataKeys.TikTok.PrivacyLevel] = "FOLLOWER_OF_CREATOR"
            }
        };

        var result = await client.PublishVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("privacy_level_not_allowed", result.ErrorCode);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/v2/post/publish/creator_info/query/", request.Uri!.AbsolutePath);
    }

    [Fact]
    public async Task PublishVideoAsync_InDirectMode_WhenTheCreatorQueryFails_FailsClosedWithoutInit()
    {
        foreach (var failing in new Func<HttpRequestMessage, HttpResponseMessage>[]
        {
            _ => HttpResponses.Status(HttpStatusCode.InternalServerError),
            _ => HttpResponses.Json(HttpStatusCode.OK, """{"data":{},"error":{"code":"rate_limit_exceeded"}}"""),
            _ => HttpResponses.Json(HttpStatusCode.OK, """{"data":{"privacy_level_options":[]},"error":{"code":"ok"}}"""),
            _ => HttpResponses.Json(HttpStatusCode.OK, "not json")
        })
        {
            var handler = new FakeHttpMessageHandler(request =>
                request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/" ? failing(request) : InitOkOrCreated(request));
            var client = CreateClient(handler);

            var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

            Assert.False(result.IsSuccess);
            Assert.Equal("creator_info_unavailable", result.ErrorCode);
            Assert.False(result.Retryable);
            Assert.Empty(PublishCalls(handler));
        }
    }

    [Fact]
    public async Task PublishVideoAsync_InDirectMode_WhenTheCreatorQueryThrows_FailsClosed()
    {
        var handler = new FakeHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/"
                ? throw new HttpRequestException("down")
                : InitOkOrCreated(request));
        var client = CreateClient(handler);

        var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal("creator_info_unavailable", result.ErrorCode);
        Assert.Empty(PublishCalls(handler));
    }

    [Fact]
    public async Task PublishVideoAsync_InInboxMode_WhenTheCreatorQueryFails_StillPublishes()
    {
        var handler = new FakeHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/"
                ? HttpResponses.Status(HttpStatusCode.InternalServerError)
                : InitOkOrCreated(request));
        var client = CreateClient(handler);
        var content = CreateContent((PlatformMetadataKeys.TikTok.Mode, "inbox"), (PlatformMetadataKeys.TikTok.VideoDurationSeconds, "60"));

        var result = await client.PublishVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task PublishVideoAsync_InInboxMode_CallsTheInboxEndpointWithoutPostInfo()
    {
        var handler = new FakeHttpMessageHandler(CreatorInfoOrInit);
        var client = CreateClient(handler);
        var content = new PublishableContent(
            "tiktok", "Caption", ["video-1"],
            PlatformMetadata: new Dictionary<string, string> { [PlatformMetadataKeys.TikTok.Mode] = "inbox" });

        var result = await client.PublishVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        var calls = PublishCalls(handler);
        Assert.Equal("/v2/post/publish/inbox/video/init/", calls[0].Uri!.AbsolutePath);
        var body = JsonDocument.Parse(calls[0].Body).RootElement;
        Assert.False(body.TryGetProperty("post_info", out _));
        Assert.Equal("FILE_UPLOAD", body.GetProperty("source_info").GetProperty("source").GetString());
        Assert.DoesNotContain(handler.Requests, r => r.Uri!.AbsolutePath.Contains("creator_info", StringComparison.Ordinal));
    }

    private static PublishableContent ContentWithoutMode() => new(
        "tiktok", "Caption", ["video-1"],
        PlatformMetadata: new Dictionary<string, string> { [PlatformMetadataKeys.TikTok.PrivacyLevel] = "SELF_ONLY" });

    [Fact]
    public async Task PublishVideoAsync_WithoutAMode_UsesTheInboxByDefault()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler);

        await client.PublishVideoAsync(ContentWithoutMode(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal("/v2/post/publish/inbox/video/init/", PublishCalls(handler)[0].Uri!.AbsolutePath);
    }

    [Fact]
    public async Task PublishVideoAsync_WithoutAModeAndADirectDefault_UsesDirectPost()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler, new TikTokOptions { AccessToken = "token-123", OpenId = "open-1", DefaultMode = "direct" });

        await client.PublishVideoAsync(ContentWithoutMode(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal("/v2/post/publish/video/init/", PublishCalls(handler)[0].Uri!.AbsolutePath);
    }

    [Fact]
    public async Task PublishVideoAsync_AnExplicitModeWinsOverTheConfiguredDefault()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler, new TikTokOptions { AccessToken = "token-123", OpenId = "open-1", DefaultMode = "inbox" });

        await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal("/v2/post/publish/video/init/", PublishCalls(handler)[0].Uri!.AbsolutePath);
    }

    [Fact]
    public async Task PublishVideoAsync_WithAnInvalidConfiguredDefaultMode_Fails()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler, new TikTokOptions { AccessToken = "token-123", OpenId = "open-1", DefaultMode = "schedule" });

        var result = await client.PublishVideoAsync(ContentWithoutMode(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal("invalid_mode", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PublishVideoAsync_WithAnUnknownMode_Fails()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler);

        var result = await client.PublishVideoAsync(
            CreateContent((PlatformMetadataKeys.TikTok.Mode, "schedule")), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_mode", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }
    private static MemoryStream Video(params byte[] bytes) => new(bytes);

    [Fact]
    public async Task PublishVideoAsync_SplitsALargeVideoIntoChunksWithContentRanges()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler, new TikTokOptions { AccessToken = "token-123", OpenId = "open-1", ChunkSizeBytes = 4 });

        var result = await client.PublishVideoAsync(
            CreateContent(), Video(0, 1, 2, 3, 4, 5, 6, 7, 8, 9), 10, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        var sourceInfo = InitBody(handler).GetProperty("source_info");
        Assert.Equal(10, sourceInfo.GetProperty("video_size").GetInt64());
        Assert.Equal(4, sourceInfo.GetProperty("chunk_size").GetInt64());
        Assert.Equal(2, sourceInfo.GetProperty("total_chunk_count").GetInt64());
        var uploads = PublishCalls(handler).Where(r => r.Method == HttpMethod.Put).ToList();
        Assert.Equal(2, uploads.Count);
        Assert.Equal("bytes 0-3/10", uploads[0].Header("Content-Range"));
        Assert.Equal([0, 1, 2, 3], uploads[0].BodyBytes);
        Assert.Equal("bytes 4-9/10", uploads[1].Header("Content-Range"));
        Assert.Equal([4, 5, 6, 7, 8, 9], uploads[1].BodyBytes);
        Assert.All(uploads, upload => Assert.Equal("video/mp4", upload.Header("Content-Type")));
    }

    [Fact]
    public async Task PublishVideoAsync_WithAVideoNotLargerThanTheChunk_SendsOneChunkOfTheWholeFile()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler, new TikTokOptions { AccessToken = "token-123", OpenId = "open-1", ChunkSizeBytes = 4 });

        await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        var sourceInfo = InitBody(handler).GetProperty("source_info");
        Assert.Equal(3, sourceInfo.GetProperty("chunk_size").GetInt64());
        Assert.Equal(1, sourceInfo.GetProperty("total_chunk_count").GetInt64());
        var upload = Assert.Single(PublishCalls(handler), r => r.Method == HttpMethod.Put);
        Assert.Equal("bytes 0-2/3", upload.Header("Content-Range"));
    }

    [Fact]
    public async Task PublishVideoAsync_NeverSendsTheAccessTokenToTheUploadUrl()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler);

        await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        var upload = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Put);
        Assert.Null(upload.Header("Authorization"));
    }

    [Theory]
    [InlineData("init-error-unaudited-client.json", HttpStatusCode.OK, "unaudited_client_can_only_post_to_private_accounts", false)]
    [InlineData("init-error-spam-risk.json", HttpStatusCode.OK, "spam_risk_too_many_posts", false)]
    [InlineData("init-error-rate-limit.json", HttpStatusCode.OK, "rate_limit_exceeded", true)]
    [InlineData("init-error-rate-limit.json", HttpStatusCode.TooManyRequests, "rate_limit_exceeded", true)]
    [InlineData("init-error-token-invalid.json", HttpStatusCode.Unauthorized, "access_token_invalid", false)]
    [InlineData("init-error-scope.json", HttpStatusCode.Forbidden, "scope_not_authorized", false)]
    [InlineData("init-error-url-ownership.json", HttpStatusCode.BadRequest, "url_ownership_unverified", false)]
    public async Task PublishVideoAsync_MapsTikTokInitErrorsToStableCodesAndRetryability(
        string fixture, HttpStatusCode status, string expectedCode, bool expectedRetryable)
    {
        var handler = new FakeHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/"
                ? HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("creator-info-success.json"))
                : HttpResponses.Json(status, FixtureFile.ReadText(fixture)));
        var client = CreateClient(handler);

        var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(expectedCode, result.ErrorCode);
        Assert.Equal(expectedRetryable, result.Retryable);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorDescription));
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Put);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    public async Task PublishVideoAsync_WhenInitFailsWithoutAnErrorEnvelope_ClassifiesByStatus(
        HttpStatusCode status, bool expectedRetryable)
    {
        var handler = new FakeHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/"
                ? HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("creator-info-success.json"))
                : HttpResponses.Json(status, "gateway\nerror"));
        var client = CreateClient(handler);

        var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal(PublishFailures.KindForStatus((int)status), result.ErrorCode);
        Assert.Equal((int)status, result.HttpStatus);
        Assert.Equal(expectedRetryable, result.Retryable);
        Assert.Equal($"HTTP {(int)status}: gateway error", result.ErrorDescription);
    }

    [Fact]
    public async Task PublishVideoAsync_WithAnUnknownSpamRiskCode_IsNotRetryable()
    {
        var handler = new FakeHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/"
                ? HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("creator-info-success.json"))
                : HttpResponses.Json(HttpStatusCode.OK, """{"error":{"code":"spam_risk_new_thing","message":""}}"""));
        var client = CreateClient(handler);

        var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal("spam_risk_new_thing", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Equal("TikTok blocked the post as a spam risk.", result.ErrorDescription);
    }

    [Fact]
    public async Task PublishVideoAsync_BoundsTheErrorDescription()
    {
        var longMessage = new string('x', 2_000);
        var handler = new FakeHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/"
                ? HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("creator-info-success.json"))
                : HttpResponses.Json(HttpStatusCode.OK, "{\"error\":{\"code\":\"invalid_param\",\"message\":\"" + longMessage + "\"}}"));
        var client = CreateClient(handler);

        var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal(500, result.ErrorDescription!.Length);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task PublishVideoAsync_WhenUploadFails_RetryabilityFollowsTheStatus(HttpStatusCode status, bool expectedRetryable)
    {
        var handler = new FakeHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath.StartsWith("/v2/post/publish/", StringComparison.Ordinal)
                ? InitOkOrCreated(request)
                : HttpResponses.Status(status));
        var client = CreateClient(handler);

        var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal("upload_failed", result.ErrorCode);
        Assert.Equal(expectedRetryable, result.Retryable);
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("inbox")]
    public async Task PublishVideoAsync_WhenTheVideoExceedsTheCreatorMaxDuration_FailsBeforeInit(string mode)
    {
        var handler = new FakeHttpMessageHandler(CreatorInfoOrInit);
        var client = CreateClient(handler);
        var content = CreateContent(
            (PlatformMetadataKeys.TikTok.Mode, mode), (PlatformMetadataKeys.TikTok.VideoDurationSeconds, "181"));

        var result = await client.PublishVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("video_too_long", result.ErrorCode);
        Assert.False(result.Retryable);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/v2/post/publish/creator_info/query/", request.Uri!.AbsolutePath);
    }

    [Fact]
    public async Task PublishVideoAsync_WhenTheVideoIsExactlyTheCreatorMaxDuration_Publishes()
    {
        var handler = new FakeHttpMessageHandler(CreatorInfoOrInit);
        var client = CreateClient(handler);
        var content = CreateContent((PlatformMetadataKeys.TikTok.VideoDurationSeconds, "180"));

        var result = await client.PublishVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task PublishVideoAsync_InInboxMode_WhenTheCreatorQueryFailsAndDurationIsGiven_StillPublishes()
    {
        var handler = new FakeHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/"
                ? HttpResponses.Status(HttpStatusCode.InternalServerError)
                : InitOkOrCreated(request));
        var client = CreateClient(handler);
        var content = CreateContent(
            (PlatformMetadataKeys.TikTok.Mode, "inbox"), (PlatformMetadataKeys.TikTok.VideoDurationSeconds, "9999"));

        var result = await client.PublishVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task PublishVideoAsync_InInboxModeWithADurationWithinTheLimit_PublishesToTheInbox()
    {
        var handler = new FakeHttpMessageHandler(CreatorInfoOrInit);
        var client = CreateClient(handler);
        var content = CreateContent(
            (PlatformMetadataKeys.TikTok.Mode, "inbox"), (PlatformMetadataKeys.TikTok.VideoDurationSeconds, "60"));

        var result = await client.PublishVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("/v2/post/publish/inbox/video/init/", PublishCalls(handler)[0].Uri!.AbsolutePath);
    }

    [Fact]
    public async Task PublishVideoAsync_OnATransportErrorAfterTheInitWasSent_IsNotRetryable()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new HttpRequestException("connection reset"));
        var client = CreateClient(handler, new TikTokOptions { AccessToken = "token-123", OpenId = "open-1" });
        var content = CreateContent((PlatformMetadataKeys.TikTok.Mode, "inbox"));

        var result = await client.PublishVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task PublishVideoAsync_OnATransportError_IsRetryableWhenTheIdempotencyKeyIsHonoured()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new HttpRequestException("connection reset"));
        var client = CreateClient(handler, new TikTokOptions { AccessToken = "token-123", OpenId = "open-1", IdempotencyKeyHonoured = true });
        var content = CreateContent((PlatformMetadataKeys.TikTok.Mode, "inbox"));

        var result = await client.PublishVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task PublishVideoAsync_OnAFailureBeforeTheRequestLeft_IsRetryable()
    {
        foreach (Exception failure in new Exception[]
        {
            new HttpRequestException(HttpRequestError.NameResolutionError, "no such host"),
            new HttpRequestException(HttpRequestError.SecureConnectionError, "handshake"),
            new HttpRequestException("refused", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused))
        })
        {
            var handler = new FakeHttpMessageHandler(_ => throw failure);
            var client = CreateClient(handler, new TikTokOptions { AccessToken = "token-123", OpenId = "open-1" });
            var content = CreateContent((PlatformMetadataKeys.TikTok.Mode, "inbox"));

            var result = await client.PublishVideoAsync(content, Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

            Assert.Equal("transport_error", result.ErrorCode);
            Assert.True(result.Retryable);
        }
    }

    [Theory]
    [InlineData("Access Token Invalid")]
    [InlineData("a\nb")]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("x-0123456789012345678901234567890123456789012345678901234567890123456789")]
    public async Task PublishVideoAsync_WithAProviderCodeThatIsNotAShortIdentifier_ReportsUnknownError(string code)
    {
        var body = JsonSerializer.Serialize(new { data = new { }, error = new { code, message = "Something\u0007 failed" } });
        var handler = new FakeHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath == "/v2/post/publish/creator_info/query/"
                ? HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("creator-info-success.json"))
                : HttpResponses.Json(HttpStatusCode.BadRequest, body));
        var client = CreateClient(handler);

        var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3), 3, "video/mp4", "idem-1", CancellationToken.None);

        Assert.Equal("unknown_error", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Equal("Something  failed", result.ErrorDescription);
    }

    [Fact]
    public async Task PublishVideoAsync_WhenTheStreamEndsBeforeTheDeclaredLength_FailsWithoutFinishing()
    {
        var handler = new FakeHttpMessageHandler(InitOkOrCreated);
        var client = CreateClient(handler, new TikTokOptions { AccessToken = "token-123", OpenId = "open-1", ChunkSizeBytes = 4 });

        var result = await client.PublishVideoAsync(CreateContent(), Video(1, 2, 3, 4, 5), 10, "video/mp4", "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("upload_failed", result.ErrorCode);
    }
}
