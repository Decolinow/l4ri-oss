using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.YouTube.Configuration;
using Lari.AI.Social.YouTube.Infrastructure;
using Xunit;

namespace Lari.AI.Social.YouTube.Tests.Infrastructure;

/// <summary>The stable error kinds, retryability and Retry-After of the YouTube upload.</summary>
public sealed class YouTubePublishFailureTests
{
    private const string Session = "https://upload.googleapis.com/session/abc?upload_id=SESSION-SECRET-1";

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, Action<HttpResponseMessage>? configure = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent("{\"error\":\"nope\"}", Encoding.UTF8, "application/json") };
        configure?.Invoke(response);
        return response;
    }

    private static Task<PublishResult> Upload(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    {
        var client = new YouTubeDataApiUploadClient(
            new HttpClient(new DelegateHandler(send)) { BaseAddress = new Uri("https://www.googleapis.com") },
            Microsoft.Extensions.Options.Options.Create(new YouTubeOptions { AccessToken = "token", RequestTimeoutSeconds = 1, UploadTimeoutSeconds = 1 }));
        var content = new PublishableContent(
            "youtube", "Hello", ["content/v"],
            PlatformMetadata: new Dictionary<string, string> { [PlatformMetadataKeys.YouTube.MadeForKids] = "false" });
        return client.UploadVideoAsync(content, new MemoryStream([1, 2, 3]), 3, "video/mp4", "idem-1", TestContext.Current.CancellationToken);
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> InitThen(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> put)
        => (request, ct) => request.Method == HttpMethod.Post
            ? Task.FromResult(Reply(HttpStatusCode.OK, r => r.Headers.Location = new Uri(Session)))
            : put(request, ct);

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Hang()
        => async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

    [Theory]
    [InlineData(429, "rate_limited", true)]
    [InlineData(401, "unauthorized", false)]
    [InlineData(403, "forbidden", false)]
    [InlineData(400, "invalid_request", false)]
    [InlineData(503, "server_error", true)]
    public async Task A_status_at_session_init_maps_to_the_stable_code(int status, string code, bool retryable)
    {
        var result = await Upload((_, _) => Task.FromResult(Reply((HttpStatusCode)status)));

        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(code, result.ErrorKind);
        Assert.Equal(retryable, result.Retryable);
        Assert.Equal(status, result.HttpStatus);
        Assert.StartsWith($"HTTP {status}", result.ErrorDescription, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(429, "rate_limited", true)]
    [InlineData(401, "unauthorized", false)]
    [InlineData(403, "forbidden", false)]
    [InlineData(400, "invalid_request", false)]
    [InlineData(500, "server_error", false)]
    public async Task A_status_at_the_video_put_keeps_the_upload_failed_code_and_maps_the_kind(int status, string kind, bool retryable)
    {
        var result = await Upload(InitThen((_, _) => Task.FromResult(Reply((HttpStatusCode)status))));

        Assert.Equal("upload_failed", result.ErrorCode);
        Assert.Equal(kind, result.ErrorKind);
        Assert.Equal(retryable, result.Retryable);
        Assert.Equal(status, result.HttpStatus);
    }

    [Fact]
    public async Task A_429_with_retry_after_exposes_the_wait_at_either_step()
    {
        var init = await Upload((_, _) => Task.FromResult(Reply((HttpStatusCode)429, r => r.Headers.TryAddWithoutValidation("Retry-After", "11"))));
        var put = await Upload(InitThen((_, _) => Task.FromResult(Reply(
            (HttpStatusCode)429, r => r.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(2))))));

        Assert.Equal(TimeSpan.FromSeconds(11), init.RetryAfter);
        Assert.InRange(put.RetryAfter!.Value, TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task A_timeout_at_session_init_is_retryable_and_creates_nothing()
    {
        var result = await Upload(Hang());

        Assert.Equal("request_timeout", result.ErrorCode);
        Assert.Equal(PublishErrorKinds.TransportError, result.ErrorKind);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task A_timeout_of_the_video_put_is_outcome_unknown_with_no_identifier_and_says_so()
    {
        var result = await Upload(InitThen(Hang()));

        Assert.Equal(YouTubeErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.Equal(PublishErrorKinds.OutcomeUnknown, result.ErrorKind);
        Assert.False(result.Retryable);
        Assert.Null(result.ReconciliationId);
        Assert.Contains("no identifier", result.ErrorDescription, StringComparison.Ordinal);
        Assert.DoesNotContain("SESSION-SECRET-1", result.ErrorDescription, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_connection_that_never_opened_is_a_retryable_transport_error()
    {
        var result = await Upload((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.Equal(PublishErrorKinds.TransportError, result.ErrorKind);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task A_2xx_put_without_a_valid_video_id_is_outcome_unknown()
    {
        var result = await Upload(InitThen((_, _) => Task.FromResult(Reply(HttpStatusCode.OK))));

        Assert.Equal("invalid_upload_response", result.ErrorCode);
        Assert.Equal(PublishErrorKinds.OutcomeUnknown, result.ErrorKind);
    }
}
