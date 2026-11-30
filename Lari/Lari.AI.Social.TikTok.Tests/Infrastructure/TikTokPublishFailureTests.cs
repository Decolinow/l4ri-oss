using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Lari.AI.Social.Domain;
using Lari.AI.Social.TikTok.Configuration;
using Lari.AI.Social.TikTok.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.TikTok.Tests.Infrastructure;

/// <summary>The stable error kinds, Retry-After and reconciliation identifier of the TikTok publish.</summary>
public sealed class TikTokPublishFailureTests
{
    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body, Action<HttpResponseMessage>? configure = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        configure?.Invoke(response);
        return response;
    }

    private static string InitBody() => "{\"data\":{\"publish_id\":\"pub-1\",\"upload_url\":\"https://upload.tiktokapis.com/up/1\"},\"error\":{\"code\":\"ok\"}}";

    private static Task<PublishResult> Publish(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, TikTokOptions? options = null)
    {
        var client = new TikTokApiClient(
            new HttpClient(new DelegateHandler(send)) { BaseAddress = new Uri("https://open.tiktokapis.com") },
            Options.Create(options ?? new TikTokOptions { AccessToken = "token", OpenId = "open-1", RequestTimeoutSeconds = 1, UploadTimeoutSeconds = 1 }));
        return client.PublishVideoAsync(
            new PublishableContent("tiktok", "hello", ["content/a"]), new MemoryStream([1, 2, 3]), 3, "video/mp4", "idem-1",
            TestContext.Current.CancellationToken);
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> InitThen(
        Func<HttpResponseMessage> put)
        => (request, _) => Task.FromResult(request.Method == HttpMethod.Put ? put() : Json(HttpStatusCode.OK, InitBody()));

    private static async Task<HttpResponseMessage> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(429, "rate_limited", true)]
    [InlineData(401, "unauthorized", false)]
    [InlineData(403, "forbidden", false)]
    [InlineData(400, "invalid_request", false)]
    [InlineData(500, "server_error", true)]
    public async Task A_status_with_no_error_envelope_maps_to_the_stable_code(int status, string code, bool retryable)
    {
        var result = await Publish((_, _) => Task.FromResult(Json((HttpStatusCode)status, "oops")));

        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(code, result.ErrorKind);
        Assert.Equal(retryable, result.Retryable);
        Assert.Equal(status, result.HttpStatus);
        Assert.StartsWith($"HTTP {status}", result.ErrorDescription, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("access_token_invalid", "unauthorized", false)]
    [InlineData("scope_not_authorized", "forbidden", false)]
    [InlineData("spam_risk_too_many_posts", "forbidden", false)]
    [InlineData("rate_limit_exceeded", "rate_limited", true)]
    [InlineData("invalid_param", "invalid_request", false)]
    [InlineData("internal_error", "server_error", true)]
    public async Task A_tiktok_code_keeps_its_code_and_gets_the_stable_kind(string tiktokCode, string kind, bool retryable)
    {
        var result = await Publish((_, _) => Task.FromResult(
            Json(HttpStatusCode.BadRequest, "{\"error\":{\"code\":\"" + tiktokCode + "\",\"message\":\"m\"}}")));

        Assert.Equal(tiktokCode, result.ErrorCode);
        Assert.Equal(kind, result.ErrorKind);
        Assert.Equal(retryable, result.Retryable);
        Assert.Equal(400, result.HttpStatus);
    }

    [Fact]
    public async Task A_429_with_retry_after_exposes_the_wait_in_seconds_or_as_a_date()
    {
        var seconds = await Publish((_, _) => Task.FromResult(Json(
            (HttpStatusCode)429, "{\"error\":{\"code\":\"rate_limit_exceeded\"}}", r => r.Headers.TryAddWithoutValidation("Retry-After", "20"))));
        var date = await Publish((_, _) => Task.FromResult(Json(
            (HttpStatusCode)429, "busy", r => r.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(2)))));

        Assert.Equal(TimeSpan.FromSeconds(20), seconds.RetryAfter);
        Assert.InRange(date.RetryAfter!.Value, TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task An_init_timeout_is_outcome_unknown_and_has_no_identifier()
    {
        var result = await Publish((_, ct) => Hang(ct));

        Assert.Equal(PublishErrorKinds.OutcomeUnknown, result.ErrorKind);
        Assert.Equal("tiktok_outcome_unknown", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Null(result.ReconciliationId);
        Assert.Contains("no identifier", result.ErrorDescription, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_connection_that_never_opened_is_a_retryable_transport_error()
    {
        var result = await Publish((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.Equal(PublishErrorKinds.TransportError, result.ErrorKind);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task An_ambiguous_init_transport_failure_is_outcome_unknown_and_not_retryable()
    {
        var result = await Publish((_, _) => throw new HttpRequestException("reset"));

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.Equal(PublishErrorKinds.OutcomeUnknown, result.ErrorKind);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task A_chunk_timeout_after_the_init_carries_the_publish_id()
    {
        var result = await Publish((request, ct) => request.Method == HttpMethod.Put
            ? Hang(ct)
            : Task.FromResult(Json(HttpStatusCode.OK, InitBody())));

        Assert.Equal("request_timeout", result.ErrorCode);
        Assert.Equal(PublishErrorKinds.TransportError, result.ErrorKind);
        Assert.True(result.Retryable);
        Assert.Equal("pub-1", result.ReconciliationId);
    }

    [Theory]
    [InlineData(429, "rate_limited", true)]
    [InlineData(403, "forbidden", false)]
    [InlineData(500, "server_error", true)]
    public async Task A_chunk_status_after_the_init_carries_the_publish_id_and_the_stable_kind(int status, string kind, bool retryable)
    {
        var result = await Publish(InitThen(() => Json((HttpStatusCode)status, "no", r =>
        {
            if (status == 429)
            {
                r.Headers.TryAddWithoutValidation("Retry-After", "5");
            }
        })));

        Assert.Equal("upload_failed", result.ErrorCode);
        Assert.Equal(kind, result.ErrorKind);
        Assert.Equal(retryable, result.Retryable);
        Assert.Equal("pub-1", result.ReconciliationId);
        Assert.Equal(status, result.HttpStatus);
        Assert.Equal(status == 429 ? TimeSpan.FromSeconds(5) : null, result.RetryAfter);
    }

    [Fact]
    public async Task A_failure_before_the_init_carries_no_identifier()
    {
        var result = await Publish((_, _) => Task.FromResult(Json(HttpStatusCode.BadRequest, "no")));

        Assert.Null(result.ReconciliationId);
    }
}
