using System.Net;
using System.Text;
using Lari.AI.Social.Domain;
using Lari.AI.Social.TikTok.Configuration;
using Lari.AI.Social.TikTok.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.TikTok.Tests.Infrastructure;

/// <summary>Redirects, bounded responses, deadlines, redaction and upload-URL checks of the TikTok clients.</summary>
public sealed class TikTokHardeningTests
{
    private const string Token = "tiktok-secret-access-token";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public readonly List<string> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add($"{request.Method} {request.RequestUri}");
            }

            return send(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Redirect(HttpStatusCode status = HttpStatusCode.Found)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri("https://elsewhere.example/steal");
        return response;
    }

    private static async Task<HttpResponseMessage> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    private static string InitBody(string uploadUrl = "https://upload.tiktokapis.com/up/1")
        => "{\"data\":{\"publish_id\":\"pub-1\",\"upload_url\":\"" + uploadUrl + "\"},\"error\":{\"code\":\"ok\"}}";

    private static string Oversized() => new('x', 300 * 1024);

    private static TikTokOptions Opts(int request = 1, int upload = 1) => new()
    {
        AccessToken = Token,
        OpenId = "open-1",
        RequestTimeoutSeconds = request,
        UploadTimeoutSeconds = upload,
    };

    private static TikTokApiClient Client(HttpMessageHandler handler, TikTokOptions? options = null)
        => new(new HttpClient(handler) { BaseAddress = new Uri("https://open.tiktokapis.com") }, Options.Create(options ?? Opts()));

    private static TikTokPublishingStatusAdapter Adapter(HttpMessageHandler handler)
        => new(new HttpClient(handler) { BaseAddress = new Uri("https://open.tiktokapis.com") }, Options.Create(Opts()));

    private static Task<PublishResult> Publish(TikTokApiClient client)
        => client.PublishVideoAsync(
            new PublishableContent("tiktok", "hello", ["content/a"]), new MemoryStream([1, 2, 3]), 3, "video/mp4", "idem-1", Ct);

    private static Task<PublishingStatusSnapshot> Status(TikTokPublishingStatusAdapter adapter)
        => adapter.GetStatusAsync(new PublishingStatusRequest("tiktok", "pub-1"), Ct);

    // Init succeeds; the upload PUT is answered by the given function.
    private static DelegateHandler InitThen(Func<HttpResponseMessage> put)
        => new((request, _) => Task.FromResult(request.Method == HttpMethod.Put ? put() : Json(HttpStatusCode.OK, InitBody())));

    [Fact]
    public async Task RedirectedInit_IsAFailureWithItsStatusAndNotFollowed()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(Redirect()));

        var result = await Publish(Client(handler));

        Assert.False(result.IsSuccess);
        Assert.Equal(302, result.HttpStatus);
        Assert.False(result.Retryable);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RedirectedChunkUpload_IsAFailureWithItsStatusAndNotFollowed()
    {
        var handler = InitThen(() => Redirect());

        var result = await Publish(Client(handler));

        Assert.Equal("upload_failed", result.ErrorCode);
        Assert.Equal(302, result.HttpStatus);
        Assert.False(result.Retryable);
        Assert.Equal(2, handler.Requests.Count);
        Assert.DoesNotContain(handler.Requests, request => request.Contains("elsewhere.example", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RedirectedStatusFetch_IsAnUnknownSnapshotWithItsStatus()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(Redirect()));

        var snapshot = await Status(Adapter(handler));

        Assert.Equal(PublishingRemoteStatus.Unknown, snapshot.Status);
        Assert.Equal("302", snapshot.ErrorCode);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task OversizedInitResponse_IsNotRetryableResponseTooLarge()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, Oversized())));

        var result = await Publish(Client(handler));

        Assert.Equal("response_too_large", result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task OversizedChunkResponse_IsNotRetryableResponseTooLarge()
    {
        var handler = InitThen(() => Json(HttpStatusCode.OK, Oversized()));

        var result = await Publish(Client(handler));

        Assert.Equal("response_too_large", result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task OversizedStatusResponse_IsAnUnknownSnapshot()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, Oversized())));

        var snapshot = await Status(Adapter(handler));

        Assert.Equal("response_too_large", snapshot.ErrorCode);
    }

    [Fact]
    public async Task InitThatTimesOut_IsOutcomeUnknownAndNotRetryable()
    {
        var handler = new DelegateHandler((_, ct) => Hang(ct));

        var result = await Publish(Client(handler));

        Assert.Equal("tiktok_outcome_unknown", result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task InitThatTimesOut_IsRetryableOnlyWhenTheIdempotencyKeyIsHonoured()
    {
        var options = Opts();
        options.IdempotencyKeyHonoured = true;
        var handler = new DelegateHandler((_, ct) => Hang(ct));

        var result = await Publish(Client(handler, options));

        Assert.Equal("tiktok_outcome_unknown", result.ErrorCode);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task ChunkUpload_UsesTheUploadTimeoutNotTheRequestTimeout()
    {
        var handler = new DelegateHandler((request, ct) => request.Method == HttpMethod.Put
            ? Hang(ct)
            : Task.FromResult(Json(HttpStatusCode.OK, InitBody())));
        var started = DateTime.UtcNow;

        var result = await Publish(Client(handler, Opts(request: 30, upload: 1)));

        Assert.Equal("request_timeout", result.ErrorCode);
        Assert.True(result.Retryable);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task StatusFetchThatTimesOut_IsAnUnknownSnapshot()
    {
        var handler = new DelegateHandler((_, ct) => Hang(ct));

        var snapshot = await Status(Adapter(handler));

        Assert.Equal("request_timeout", snapshot.ErrorCode);
    }

    [Fact]
    public async Task FailureText_NeverCarriesTheAccessToken()
    {
        var body = "{\"error\":{\"code\":\"internal\",\"message\":\"bad Bearer " + Token + " access_token=" + Token + " " + new string((char)121, 2000) + "\"}}";
        var handler = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.InternalServerError, body)));

        var result = await Publish(Client(handler));

        Assert.DoesNotContain(Token, result.ErrorDescription, StringComparison.Ordinal);
        Assert.True(result.ErrorDescription!.Length <= 1_000);
    }

    [Fact]
    public async Task TransportFailureText_NeverCarriesTheAccessToken()
    {
        var handler = new DelegateHandler((_, _) => throw new HttpRequestException($"connection reset, Authorization: Bearer {Token}"));

        var result = await Publish(Client(handler));

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.DoesNotContain(Token, result.ErrorDescription, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatusFailureText_NeverCarriesTheAccessToken()
    {
        var body = "{\"error\":{\"message\":\"denied for access_token=" + Token + "\"}}";
        var handler = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.BadRequest, body)));

        var snapshot = await Status(Adapter(handler));

        Assert.DoesNotContain(Token, snapshot.ErrorDescription, StringComparison.Ordinal);
        Assert.Equal("400", snapshot.ErrorCode);
    }

    [Theory]
    [InlineData("http://upload.tiktokapis.com/up/1")]
    [InlineData("https://user:password@upload.tiktokapis.com/up/1")]
    [InlineData("not a url")]
    [InlineData("/relative/path")]
    public async Task UnacceptableUploadUrl_FailsBeforeAnyPutIsSent(string uploadUrl)
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, InitBody(uploadUrl))));

        var result = await Publish(Client(handler));

        Assert.Equal("invalid_upload_url", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Single(handler.Requests);
        Assert.DoesNotContain(handler.Requests, request => request.StartsWith("PUT", StringComparison.Ordinal));
    }
}
