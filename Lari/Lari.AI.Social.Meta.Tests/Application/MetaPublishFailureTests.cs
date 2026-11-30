using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.Meta.Tests.Application;

/// <summary>
/// The stable error kinds, retryability, Retry-After and reconciliation identifier of the Facebook and Instagram
/// publish calls. The Graph API documents no idempotency header for the feed endpoint, so a repeat of the
/// same key is a second request upstream; the Reel flow reuses its video id through the session store instead.
/// </summary>
public sealed class MetaPublishFailureTests
{
    private const string IgUserId = "17841400000000001";
    private const string ContainerId = "18000000000000001";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return send(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string body, Action<HttpResponseMessage>? configure = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        configure?.Invoke(response);
        return response;
    }

    private static string GraphError(int code, string message = "nope")
        => "{\"error\":{\"message\":\"" + message + "\",\"type\":\"OAuthException\",\"code\":" + code + "}}";

    private static Task<PublishResult> PostFeed(HttpMessageHandler handler)
    {
        var client = new MetaGraphApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Options.Create(new MetaOptions { AccessToken = "token-123", PageId = "100000000000001", RequestTimeoutSeconds = 1 }));
        return client.PublishAsync(new PublishableContent("facebook", "Hello", [], TenantId: "tenant-a"), "idem-1", Ct);
    }

    private static Task<PublishResult> PostMedia(HttpMessageHandler handler)
    {
        var client = new InstagramGraphApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Options.Create(new InstagramOptions
            {
                AccessToken = "token-123",
                IgUserId = IgUserId,
                ContainerPollIntervalSeconds = 0,
                ContainerPollAttempts = 2,
                RequestTimeoutSeconds = 1,
            }));
        return client.PublishAsync(
            new PublishableContent("instagram", "Hello", ["content/a"], TenantId: "tenant-a"),
            "https://cdn.example/a.jpg", isVideo: false, "idem-1", Ct);
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> InstagramFlow(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> publish)
        => (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/media_publish", StringComparison.Ordinal))
            {
                return publish(request, ct);
            }

            return Task.FromResult(request.Method == HttpMethod.Post
                ? Reply(HttpStatusCode.OK, $"{{\"id\":\"{ContainerId}\"}}")
                : Reply(HttpStatusCode.OK, "{\"status_code\":\"FINISHED\"}"));
        };

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Hang
        => async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

    [Theory]
    [InlineData(429, "rate_limited", true)]
    [InlineData(401, "unauthorized", false)]
    [InlineData(403, "forbidden", false)]
    [InlineData(404, "invalid_request", false)]
    [InlineData(500, "server_error", false)]
    [InlineData(503, "server_error", false)]
    public async Task A_facebook_feed_status_without_a_graph_code_maps_to_the_stable_code(int status, string code, bool retryable)
    {
        var result = await PostFeed(new DelegateHandler((_, _) => Task.FromResult(Reply((HttpStatusCode)status, "{}"))));

        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(code, result.ErrorKind);
        Assert.Equal(retryable, result.Retryable);
        Assert.Equal(status, result.HttpStatus);
        Assert.StartsWith($"HTTP {status}", result.ErrorDescription, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(190, "facebook_token_invalid", "unauthorized", false)]
    [InlineData(10, "facebook_permission_missing", "forbidden", false)]
    [InlineData(4, "facebook_rate_limited", "rate_limited", true)]
    [InlineData(100, "facebook_invalid_parameter", "invalid_request", false)]
    public async Task A_graph_code_keeps_its_platform_code_and_gets_the_stable_kind(int graphCode, string code, string kind, bool retryable)
    {
        var result = await PostFeed(new DelegateHandler((_, _) => Task.FromResult(Reply(HttpStatusCode.BadRequest, GraphError(graphCode)))));

        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(kind, result.ErrorKind);
        Assert.Equal(retryable, result.Retryable);
        Assert.Equal(400, result.HttpStatus);
    }

    [Fact]
    public async Task A_facebook_429_with_retry_after_exposes_the_wait_in_seconds_or_as_a_date()
    {
        var seconds = await PostFeed(new DelegateHandler((_, _) => Task.FromResult(
            Reply((HttpStatusCode)429, "{}", r => r.Headers.TryAddWithoutValidation("Retry-After", "45")))));
        var date = await PostFeed(new DelegateHandler((_, _) => Task.FromResult(
            Reply((HttpStatusCode)429, "{}", r => r.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(3))))));

        Assert.Equal(TimeSpan.FromSeconds(45), seconds.RetryAfter);
        Assert.InRange(date.RetryAfter!.Value, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3));
    }

    [Fact]
    public async Task The_facebook_feed_request_carries_no_idempotency_header_and_a_repeat_is_a_second_request()
    {
        var keys = new List<bool>();
        var handler = new DelegateHandler((request, _) =>
        {
            keys.Add(request.Headers.Contains("Idempotency-Key") || request.Headers.Contains("X-Lari-Idempotency-Key"));
            return Task.FromResult(Reply(HttpStatusCode.OK, "{\"id\":\"100000000000001_1\"}"));
        });

        await PostFeed(handler);
        await PostFeed(handler);

        // The Graph API documents no idempotency key for page feed posts: nothing is claimed and nothing is sent.
        Assert.Equal([false, false], keys);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task A_facebook_feed_timeout_is_outcome_unknown_with_no_identifier_and_says_so()
    {
        var result = await PostFeed(new DelegateHandler(Hang));

        Assert.Equal(FacebookErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.Equal(PublishErrorKinds.OutcomeUnknown, result.ErrorKind);
        Assert.False(result.Retryable);
        Assert.Null(result.ReconciliationId);
        Assert.Contains("no identifier", result.ErrorDescription, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_facebook_2xx_that_is_not_json_is_outcome_unknown()
    {
        var result = await PostFeed(new DelegateHandler((_, _) => Task.FromResult(Reply(HttpStatusCode.OK, "not json"))));

        Assert.Equal("invalid_publish_response", result.ErrorCode);
        Assert.Equal(PublishErrorKinds.OutcomeUnknown, result.ErrorKind);
    }

    [Fact]
    public async Task A_reel_whose_finish_is_lost_carries_the_video_id_for_the_status_adapter()
    {
        var server = new FacebookReelServer();
        var harness = new FacebookHarness(request =>
        {
            var response = server.Respond(request);
            if (server.Calls[^1] == "FINISH")
            {
                throw new HttpRequestException("connection reset");
            }

            return response;
        });
        harness.Storage.Add("vid-1", "video/mp4", [1, 2, 3]);

        var result = await harness.Adapter.PublishAsync(
            FacebookHarness.Content("My reel", ["vid-1"], "idem-1", ("facebook.format", "reel")), Ct);

        Assert.Equal(FacebookErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.Equal(PublishErrorKinds.OutcomeUnknown, result.ErrorKind);
        Assert.False(result.Retryable);
        Assert.Equal(FacebookReelServer.VideoId, result.ReconciliationId);
        Assert.DoesNotContain("no identifier", result.ErrorDescription, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(429, "rate_limited", true)]
    [InlineData(401, "unauthorized", false)]
    [InlineData(403, "forbidden", false)]
    [InlineData(400, "invalid_request", false)]
    [InlineData(500, "server_error", true)]
    public async Task An_instagram_status_while_creating_the_container_maps_to_the_stable_code(int status, string code, bool retryable)
    {
        var result = await PostMedia(new DelegateHandler((_, _) => Task.FromResult(Reply((HttpStatusCode)status, "{}"))));

        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(code, result.ErrorKind);
        Assert.Equal(retryable, result.Retryable);
        Assert.Equal(status, result.HttpStatus);
    }

    [Theory]
    [InlineData(429, "rate_limited", true)]
    [InlineData(403, "forbidden", false)]
    [InlineData(500, "server_error", false)]
    [InlineData(503, "server_error", false)]
    public async Task An_instagram_status_on_media_publish_retries_only_a_429(int status, string code, bool retryable)
    {
        var result = await PostMedia(new DelegateHandler(InstagramFlow((_, _) => Task.FromResult(Reply((HttpStatusCode)status, "{}")))));

        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(retryable, result.Retryable);
    }

    [Fact]
    public async Task An_instagram_graph_rate_limit_code_on_http_400_is_a_retryable_rate_limit()
    {
        var result = await PostMedia(new DelegateHandler(InstagramFlow(
            (_, _) => Task.FromResult(Reply(HttpStatusCode.BadRequest, GraphError(4))))));

        Assert.Equal(PublishErrorKinds.RateLimited, result.ErrorKind);
        Assert.True(result.Retryable);
        Assert.Equal(400, result.HttpStatus);
    }

    [Fact]
    public async Task An_instagram_429_with_retry_after_exposes_the_wait()
    {
        var result = await PostMedia(new DelegateHandler(InstagramFlow((_, _) => Task.FromResult(
            Reply((HttpStatusCode)429, "{}", r => r.Headers.TryAddWithoutValidation("Retry-After", "60"))))));

        Assert.Equal(TimeSpan.FromSeconds(60), result.RetryAfter);
    }

    [Fact]
    public async Task An_instagram_publish_timeout_is_outcome_unknown_and_not_retryable()
    {
        var result = await PostMedia(new DelegateHandler(InstagramFlow(Hang)));

        Assert.Equal(InstagramErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.Equal(PublishErrorKinds.OutcomeUnknown, result.ErrorKind);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task A_connection_that_never_opened_is_a_retryable_transport_error()
    {
        var facebook = await PostFeed(new DelegateHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused")));
        var instagram = await PostMedia(new DelegateHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused")));

        foreach (var result in new[] { facebook, instagram })
        {
            Assert.Equal("transport_error", result.ErrorCode);
            Assert.Equal(PublishErrorKinds.TransportError, result.ErrorKind);
            Assert.True(result.Retryable);
        }
    }
}
