using System.Net;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Social.Ports;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Infrastructure;

public sealed class InstagramGraphApiClientTests
{
    private static InstagramGraphApiClient CreateClient(HttpMessageHandler handler, InstagramOptions? options = null)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") };
        return new InstagramGraphApiClient(httpClient, Options.Create(options ?? new InstagramOptions
        {
            AccessToken = "token-123",
            IgUserId = "17841400000000001",
            ContainerPollIntervalSeconds = 0
        }));
    }

    private static PublishableContent CreateContent() => new("instagram", "Check this out!", ["content/tenant-a/asset-1"]);

    private sealed class AccountCredentialResolver : ISocialAccountCredentialResolver
    {
        public Task<SocialAccountCredential?> ResolveAsync(
            string tenantId,
            string channel,
            string accountId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<SocialAccountCredential?>(new(
                new SocialAccountReference(accountId, channel, "17841400000000002", true),
                "routed-token"));
    }

    [Fact]
    public async Task PublishAsync_ForImage_CreatesContainerThenPublishesAndReturnsMediaId()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v19.0/17841400000000001/media")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"18000000000000001"}""") };
            }

            if (request.Method == HttpMethod.Get)
            {
                return HttpResponses.Json(HttpStatusCode.OK, """{"status_code":"FINISHED"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"17900000000000001"}""") };
        });
        var client = CreateClient(handler);

        var result = await client.PublishAsync(CreateContent(), "https://cdn.example/asset-1.jpg", isVideo: false, "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("17900000000000001", result.ExternalPostId);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("image_url", handler.Requests[0].Body);
        Assert.DoesNotContain("video_url", handler.Requests[0].Body);
        Assert.Contains("18000000000000001", handler.Requests[2].Body);
    }

    [Fact]
    public async Task PublishAsync_ForVideo_SendsVideoUrlAndReelsMediaType()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v19.0/17841400000000001/media")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"18000000000000001"}""") };
            }

            if (request.Method == HttpMethod.Get)
            {
                return HttpResponses.Json(HttpStatusCode.OK, """{"status_code":"FINISHED"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"17900000000000001"}""") };
        });
        var client = CreateClient(handler);

        var result = await client.PublishAsync(CreateContent(), "https://cdn.example/asset-1.mp4", isVideo: true, "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Contains("video_url", handler.Requests[0].Body);
        Assert.Contains("REELS", handler.Requests[0].Body);
    }

    [Fact]
    public async Task PublishAsync_ForCarouselCreatesOrderedChildrenAndParentWithAiDisclosure()
    {
        var childIds = new Queue<string>(["18000000000000001", "18000000000000002", "18000000000000003"]);
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/v19.0/17841400000000001/media")
            {
                var id = childIds.Count > 0 ? childIds.Dequeue() : "18000000000000004";
                return HttpResponses.Json(HttpStatusCode.OK, $$"""{"id":"{{id}}"}""");
            }

            if (request.Method == HttpMethod.Get)
            {
                return HttpResponses.Json(HttpStatusCode.OK, """{"status_code":"FINISHED"}""");
            }

            return HttpResponses.Json(HttpStatusCode.OK, """{"id":"17900000000000001"}""");
        });
        var client = CreateClient(handler);
        var content = CreateContent() with
        {
            Caption = "Three coordinated looks",
            MediaStorageKeys = ["asset-1", "asset-2", "asset-3"],
            PlatformMetadata = new Dictionary<string, string> { [PlatformMetadataKeys.Instagram.IsAiGenerated] = "true" }
        };

        var result = await client.PublishAsync(
            content,
            new InstagramMediaItem[] { new("https://cdn.example/one.jpg", false), new("https://cdn.example/two.mp4", true), new("https://cdn.example/three.jpg", false) },
            "idem-carousel",
            null,
            CancellationToken.None);

        Assert.True(result.IsSuccess);
        var createBodies = handler.Requests.Where(request => request.Method == HttpMethod.Post && request.Uri!.AbsolutePath.EndsWith("/media", StringComparison.Ordinal)).Select(request => request.Body).ToArray();
        Assert.Equal(4, createBodies.Length);
        Assert.Contains("https://cdn.example/one.jpg", createBodies[0]);
        Assert.Contains("is_carousel_item", createBodies[0]);
        Assert.DoesNotContain("is_ai_generated", createBodies[0]);
        Assert.Contains("https://cdn.example/two.mp4", createBodies[1]);
        Assert.Contains("VIDEO", createBodies[1]);
        Assert.Contains("https://cdn.example/three.jpg", createBodies[2]);
        Assert.Contains("CAROUSEL", createBodies[3]);
        Assert.Contains("18000000000000001,18000000000000002,18000000000000003", createBodies[3]);
        Assert.Contains("is_ai_generated", createBodies[3]);
        Assert.Contains("Three coordinated looks", createBodies[3]);
        Assert.Equal("/v19.0/17841400000000001/media_publish", handler.Requests[^1].Uri!.AbsolutePath);
    }

    [Fact]
    public async Task PublishAsync_WithoutAccessToken_ReturnsNotConfiguredFailureWithoutCallingApi()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = CreateClient(handler, new InstagramOptions { IgUserId = "17841400000000001", ContainerPollIntervalSeconds = 0 });

        var result = await client.PublishAsync(CreateContent(), "https://cdn.example/asset-1.jpg", isVideo: false, "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("provider_not_configured", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PublishAsync_WhenContainerCreationFails_ReturnsFailureWithoutPublishing()
    {
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":{"message":"invalid image_url"}}""")
        });
        var client = CreateClient(handler);

        var result = await client.PublishAsync(CreateContent(), "https://cdn.example/asset-1.jpg", isVideo: false, "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_request", result.ErrorCode);
        Assert.Equal(400, result.HttpStatus);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task PublishAsync_WhenPublishStepFails_ReturnsFailure()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v19.0/17841400000000001/media")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"18000000000000001"}""") };
            }

            if (request.Method == HttpMethod.Get)
            {
                return HttpResponses.Json(HttpStatusCode.OK, """{"status_code":"FINISHED"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":{"message":"media not ready"}}""") };
        });
        var client = CreateClient(handler);

        var result = await client.PublishAsync(CreateContent(), "https://cdn.example/asset-1.mp4", isVideo: true, "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("invalid_request", result.ErrorCode);
        Assert.Equal(400, result.HttpStatus);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task PublishAsync_WithSelectedAccount_UsesTenantCredentialAndExternalInstagramId()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/v19.0/17841400000000002/media")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"18000000000000001"}""") };
            }

            if (request.Method == HttpMethod.Get)
            {
                return HttpResponses.Json(HttpStatusCode.OK, """{"status_code":"FINISHED"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"17900000000000001"}""") };
        });
        var client = new InstagramGraphApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Options.Create(new InstagramOptions { AccessToken = "host-token", IgUserId = "host-user", ContainerPollIntervalSeconds = 0 }),
            new AccountCredentialResolver());
        var content = CreateContent() with
        {
            TenantId = "tenant-a",
            PlatformMetadata = new Dictionary<string, string>
            {
                ["channelAccountId"] = "account-a",
                ["externalAccountId"] = "17841400000000002"
            }
        };

        var result = await client.PublishAsync(content, "https://cdn.example/asset-1.jpg", false, "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("routed-token", handler.Requests[0].Body);
        Assert.DoesNotContain("host-token", handler.Requests[0].Body);
        Assert.Equal("/v19.0/17841400000000002/media_publish", handler.Requests[2].Uri!.AbsolutePath);
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Script(params string[] statusBodies)
    {
        var statuses = new Queue<string>(statusBodies);
        return request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                var next = statuses.Count > 1 ? statuses.Dequeue() : statuses.Peek();
                return HttpResponses.Json(HttpStatusCode.OK, next);
            }

            return path.EndsWith("/media_publish", StringComparison.Ordinal)
                ? HttpResponses.Json(HttpStatusCode.OK, """{"id":"17900000000000001"}""")
                : HttpResponses.Json(HttpStatusCode.OK, """{"id":"18000000000000001"}""");
        };
    }

    [Fact]
    public async Task PublishAsync_ForVideo_PollsUntilFinishedThenPublishes()
    {
        var handler = new FakeHttpMessageHandler(
            Script("""{"status_code":"IN_PROGRESS"}""", """{"status_code":"FINISHED"}"""));
        var client = CreateClient(handler);

        var result = await client.PublishAsync(CreateContent(), "https://cdn.example/a.mp4", true, "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(
            ["POST /v19.0/17841400000000001/media", "GET /v19.0/18000000000000001", "GET /v19.0/18000000000000001", "POST /v19.0/17841400000000001/media_publish"],
            handler.Requests.Select(r => $"{r.Method} {r.Uri!.AbsolutePath}").ToArray());
        Assert.Equal("fields=status_code", handler.Requests[1].Uri!.Query.TrimStart('?'));
        Assert.Equal("Bearer token-123", handler.Requests[1].Header("Authorization"));
    }

    [Theory]
    [InlineData("ERROR")]
    [InlineData("EXPIRED")]
    public async Task PublishAsync_WhenTheContainerEndsInError_FailsPermanentlyWithoutPublishing(string status)
    {
        var handler = new FakeHttpMessageHandler(Script($$"""{"status_code":"{{status}}"}"""));
        var client = CreateClient(handler);

        var result = await client.PublishAsync(CreateContent(), "https://cdn.example/a.mp4", true, "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.False(result.Retryable);
        Assert.Equal("container_error", result.ErrorCode);
        Assert.DoesNotContain(handler.Requests, r => r.Uri!.AbsolutePath.EndsWith("/media_publish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PublishAsync_WhenTheContainerNeverFinishes_ReturnsARetryableFailure()
    {
        var handler = new FakeHttpMessageHandler(Script("""{"status_code":"IN_PROGRESS"}"""));
        var client = CreateClient(handler, new InstagramOptions
        {
            AccessToken = "token-123",
            IgUserId = "17841400000000001",
            ContainerPollIntervalSeconds = 0,
            ContainerPollAttempts = 3
        });

        var result = await client.PublishAsync(CreateContent(), "https://cdn.example/a.mp4", true, "idem-1", CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.True(result.Retryable);
        Assert.Equal("container_not_ready", result.ErrorCode);
        Assert.Equal(3, handler.Requests.Count(r => r.Method == HttpMethod.Get));
        Assert.DoesNotContain(handler.Requests, r => r.Uri!.AbsolutePath.EndsWith("/media_publish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PublishAsync_WhilePolling_HonoursCancellation()
    {
        using var cts = new CancellationTokenSource();
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                cts.Cancel();
                return HttpResponses.Json(HttpStatusCode.OK, """{"status_code":"IN_PROGRESS"}""");
            }

            return HttpResponses.Json(HttpStatusCode.OK, """{"id":"18000000000000001"}""");
        });
        var client = CreateClient(handler, new InstagramOptions
        {
            AccessToken = "token-123",
            IgUserId = "17841400000000001",
            ContainerPollIntervalSeconds = 0
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.PublishAsync(CreateContent(), "https://cdn.example/a.mp4", true, "idem-1", cts.Token));
    }

    private static InstagramGraphApiClient CreateClientWithStore(
        HttpMessageHandler handler, IInstagramContainerStore store, int attempts = 2)
        => new(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Options.Create(new InstagramOptions
            {
                AccessToken = "token-123",
                IgUserId = "17841400000000001",
                ContainerPollIntervalSeconds = 0,
                ContainerPollAttempts = attempts
            }),
            containerStore: store);

    [Fact]
    public async Task PublishAsync_RetriedWithTheSameIdempotencyKey_DoesNotCreateASecondContainer()
    {
        var store = new InMemoryInstagramContainerStore();
        var first = new FakeHttpMessageHandler(Script("""{"status_code":"IN_PROGRESS"}"""));
        var second = new FakeHttpMessageHandler(Script("""{"status_code":"FINISHED"}"""));
        var content = CreateContent() with { TenantId = "tenant-a" };

        var firstResult = await CreateClientWithStore(first, store)
            .PublishAsync(content, "https://cdn.example/a.mp4", true, "k1", CancellationToken.None);
        var secondResult = await CreateClientWithStore(second, store)
            .PublishAsync(content, "https://cdn.example/a.mp4", true, "k1", CancellationToken.None);

        Assert.Equal("container_not_ready", firstResult.ErrorCode);
        Assert.True(secondResult.IsSuccess);
        var creates = first.Requests.Concat(second.Requests)
            .Count(r => r.Method == HttpMethod.Post && r.Uri!.AbsolutePath.EndsWith("/media", StringComparison.Ordinal));
        Assert.Equal(1, creates);
    }

    [Fact]
    public async Task PublishAsync_AfterAContainerError_CreatesANewContainerOnTheNextAttempt()
    {
        var store = new InMemoryInstagramContainerStore();
        var first = new FakeHttpMessageHandler(Script("""{"status_code":"ERROR"}"""));
        var second = new FakeHttpMessageHandler(Script("""{"status_code":"FINISHED"}"""));
        var content = CreateContent() with { TenantId = "tenant-a" };

        var firstResult = await CreateClientWithStore(first, store)
            .PublishAsync(content, "https://cdn.example/a.mp4", true, "k1", CancellationToken.None);
        var secondResult = await CreateClientWithStore(second, store)
            .PublishAsync(content, "https://cdn.example/a.mp4", true, "k1", CancellationToken.None);

        Assert.Equal("container_error", firstResult.ErrorCode);
        Assert.True(secondResult.IsSuccess);
        Assert.Contains(second.Requests, r => r.Method == HttpMethod.Post && r.Uri!.AbsolutePath.EndsWith("/media", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PublishAsync_TheStoredContainerIsScopedToTheTenant()
    {
        var store = new InMemoryInstagramContainerStore();
        var first = new FakeHttpMessageHandler(Script("""{"status_code":"IN_PROGRESS"}"""));
        var second = new FakeHttpMessageHandler(Script("""{"status_code":"FINISHED"}"""));

        await CreateClientWithStore(first, store).PublishAsync(
            CreateContent() with { TenantId = "tenant-a" }, "https://cdn.example/a.mp4", true, "k1", CancellationToken.None);
        await CreateClientWithStore(second, store).PublishAsync(
            CreateContent() with { TenantId = "tenant-b" }, "https://cdn.example/a.mp4", true, "k1", CancellationToken.None);

        Assert.Contains(second.Requests, r => r.Method == HttpMethod.Post && r.Uri!.AbsolutePath.EndsWith("/media", StringComparison.Ordinal));
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 16, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task InMemoryContainerStore_DropsExpiredEntries()
    {
        var time = new ManualTimeProvider();
        var store = new InMemoryInstagramContainerStore(time);
        await store.SetAsync("t", "k", "c-1", time.GetUtcNow().AddHours(1), CancellationToken.None);

        Assert.Equal("c-1", await store.GetAsync("t", "k", CancellationToken.None));
        time.Now = time.Now.AddHours(2);
        Assert.Null(await store.GetAsync("t", "k", CancellationToken.None));
    }
    private static PublishableContent ContentWith(params (string Key, string Value)[] entries)
        => CreateContent() with { PlatformMetadata = entries.ToDictionary(e => e.Key, e => e.Value) };

    private static System.Text.Json.JsonElement CreateBody(FakeHttpMessageHandler handler)
        => System.Text.Json.JsonDocument.Parse(handler.Requests[0].Body).RootElement.Clone();

    [Fact]
    public async Task PublishAsync_ForVideo_SendsAiDisclosureCoverAndShareToFeed()
    {
        var handler = new FakeHttpMessageHandler(Script("""{"status_code":"FINISHED"}"""));
        var client = CreateClient(handler);
        var content = ContentWith(
            (PlatformMetadataKeys.Instagram.IsAiGenerated, "true"),
            (PlatformMetadataKeys.Instagram.ShareToFeed, "false"),
            (PlatformMetadataKeys.Instagram.PaidPartnership, "true"),
            (PlatformMetadataKeys.Instagram.SponsorIds, "11, 22"));

        var result = await client.PublishAsync(
            content, "https://cdn.example/a.mp4", true, "idem-1", "https://cdn.example/cover.jpg", CancellationToken.None);

        Assert.True(result.IsSuccess);
        var body = CreateBody(handler);
        Assert.True(body.GetProperty("is_ai_generated").GetBoolean());
        Assert.False(body.GetProperty("share_to_feed").GetBoolean());
        Assert.Equal("https://cdn.example/cover.jpg", body.GetProperty("cover_url").GetString());
        Assert.True(body.GetProperty("is_paid_partnership").GetBoolean());
        Assert.Equal(["11", "22"], body.GetProperty("branded_content_sponsor_ids").EnumerateArray().Select(e => e.GetString()).ToArray());
    }

    [Fact]
    public async Task PublishAsync_OmitsOptionalFieldsThatWereNotProvided()
    {
        var handler = new FakeHttpMessageHandler(Script("""{"status_code":"FINISHED"}"""));
        var client = CreateClient(handler);

        await client.PublishAsync(CreateContent(), "https://cdn.example/a.mp4", true, "idem-1", CancellationToken.None);

        var names = CreateBody(handler).EnumerateObject().Select(p => p.Name).Order().ToArray();
        Assert.Equal(["access_token", "caption", "media_type", "video_url"], names);
    }

    [Fact]
    public async Task PublishAsync_WithAnUnknownMetadataKey_StillPublishes()
    {
        var handler = new FakeHttpMessageHandler(Script("""{"status_code":"FINISHED"}"""));
        var client = CreateClient(handler);

        var result = await client.PublishAsync(
            ContentWith(("x.future", "1")), "https://cdn.example/a.mp4", true, "idem-1", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.DoesNotContain("x.future", handler.Requests[0].Body);
    }

    [Fact]
    public async Task PublishAsync_WithMoreThanTwoSponsorIds_FailsBeforeAnyRequest()
    {
        var handler = new FakeHttpMessageHandler(Script("""{"status_code":"FINISHED"}"""));
        var client = CreateClient(handler);

        var result = await client.PublishAsync(
            ContentWith((PlatformMetadataKeys.Instagram.SponsorIds, "1,2,3")),
            "https://cdn.example/a.mp4", true, "idem-1", CancellationToken.None);

        Assert.Equal("invalid_sponsor_ids", result.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task PublishAsync_ForAnImage_DoesNotSendTheCoverOrShareToFeed()
    {
        var handler = new FakeHttpMessageHandler(Script("""{"status_code":"FINISHED"}"""));
        var client = CreateClient(handler);

        await client.PublishAsync(
            ContentWith((PlatformMetadataKeys.Instagram.ShareToFeed, "true"), (PlatformMetadataKeys.Instagram.IsAiGenerated, "true")),
            "https://cdn.example/a.jpg", false, "idem-1", "https://cdn.example/cover.jpg", CancellationToken.None);

        var body = CreateBody(handler);
        Assert.False(body.TryGetProperty("cover_url", out _));
        Assert.False(body.TryGetProperty("share_to_feed", out _));
        Assert.True(body.GetProperty("is_ai_generated").GetBoolean());
    }
}
