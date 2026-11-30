using System.Net;
using System.Text;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.YouTube.Configuration;
using Lari.AI.Social.YouTube.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Social.YouTube.Tests.Infrastructure;

/// <summary>Per-call deadlines, bounded responses, id validation, redaction and unknown-outcome uploads for YouTube.</summary>
public sealed class YouTubeHardeningTests
{
    private const string Token = "yt-secret-token-value";
    private const string VideoId = "dQw4w9WgXcQ";
    private const string Session = "https://upload.googleapis.com/session/abc?upload_id=SESSION-SECRET-1";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public readonly List<HttpMethod> Methods = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Methods)
            {
                Methods.Add(request.Method);
            }

            return send(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage SessionResponse(string location = Session)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.Location = new Uri(location);
        return response;
    }

    private static async Task<HttpResponseMessage> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    private static YouTubeDataApiUploadClient CreateClient(HttpMessageHandler handler)
        => new(
            new HttpClient(handler) { BaseAddress = new Uri("https://www.googleapis.com") },
            Microsoft.Extensions.Options.Options.Create(new YouTubeOptions
            {
                AccessToken = Token,
                RequestTimeoutSeconds = 1,
                UploadTimeoutSeconds = 1,
            }));

    private static PublishableContent Content() => new(
        "youtube", "Hello", ["content/v"],
        PlatformMetadata: new Dictionary<string, string> { [PlatformMetadataKeys.YouTube.MadeForKids] = "false" });

    private static Task<PublishResult> Upload(YouTubeDataApiUploadClient client)
        => client.UploadVideoAsync(Content(), new MemoryStream([1, 2, 3]), 3, "video/mp4", "idem-1", Ct);

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> SessionThen(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> upload)
        => (request, ct) => request.Method == HttpMethod.Post ? Task.FromResult(SessionResponse()) : upload(request, ct);

    [Fact]
    public async Task UploadPut_ThatTimesOut_IsOutcomeUnknownAndNotRetryable()
    {
        var handler = new DelegateHandler(SessionThen((_, ct) => Hang(ct)));

        var result = await Upload(CreateClient(handler));

        Assert.False(result.IsSuccess);
        Assert.Equal(YouTubeErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Contains("may or may not", result.ErrorDescription);
        Assert.Equal([HttpMethod.Post, HttpMethod.Put], handler.Methods);
    }

    [Fact]
    public async Task UploadPut_WithAnAmbiguousTransportFailure_IsOutcomeUnknown()
    {
        var handler = new DelegateHandler(SessionThen((_, _) => throw new HttpRequestException("connection reset")));

        var result = await Upload(CreateClient(handler));

        Assert.Equal(YouTubeErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task UploadPut_WhoseConnectionCouldNotBeOpened_IsAPlainTransportError()
    {
        var handler = new DelegateHandler(SessionThen((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused")));

        var result = await Upload(CreateClient(handler));

        Assert.Equal("transport_error", result.ErrorCode);
    }

    [Fact]
    public async Task SessionInit_ThatTimesOut_IsRetryableBecauseNoVideoWasSent()
    {
        var handler = new DelegateHandler((_, ct) => Hang(ct));

        var result = await Upload(CreateClient(handler));

        Assert.Equal("request_timeout", result.ErrorCode);
        Assert.True(result.Retryable);
        Assert.Equal([HttpMethod.Post], handler.Methods);
    }

    [Theory]
    [InlineData("http://upload.googleapis.com/session/abc")]
    [InlineData("https://evil.example.com/session/abc")]
    [InlineData("https://user:pw@upload.googleapis.com/session/abc")]
    [InlineData("https://googleapis.com.evil.example/session/abc")]
    public async Task SessionLocation_OnAnUntrustedHost_IsRefusedAndNoVideoIsSent(string location)
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(SessionResponse(location)));

        var result = await Upload(CreateClient(handler));

        Assert.Equal("invalid_init_response", result.ErrorCode);
        Assert.Equal([HttpMethod.Post], handler.Methods);
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("../../x")]
    [InlineData("short")]
    [InlineData("dQw4w9WgXcQ1")]
    public async Task ReturnedVideoId_ThatIsNotAVideoId_IsRejected(string id)
    {
        var handler = new DelegateHandler(SessionThen((_, _) => Task.FromResult(Json(HttpStatusCode.OK, $$"""{"id":"{{id}}"}"""))));

        var result = await Upload(CreateClient(handler));

        Assert.Equal("invalid_upload_response", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Contains("may have been created", result.ErrorDescription);
    }

    [Fact]
    public async Task UnreadableUploadResponse_IsAFailureNotAnException()
    {
        var handler = new DelegateHandler(SessionThen((_, _) => Task.FromResult(Json(HttpStatusCode.OK, "not json"))));

        var result = await Upload(CreateClient(handler));

        Assert.Equal("invalid_upload_response", result.ErrorCode);
    }

    [Fact]
    public async Task FailureText_RedactsTokenAndSessionSecretBeforeTruncation()
    {
        var padded = new string('x', 980) + Token + " access_token=" + Token + " upload_id=SESSION-SECRET-1";

        var initFailure = await Upload(CreateClient(new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.BadRequest, padded)))));
        Assert.DoesNotContain(Token, initFailure.ErrorDescription);
        Assert.True(initFailure.ErrorDescription!.Length <= 1_000);

        var putFailure = await Upload(CreateClient(new DelegateHandler(SessionThen((_, _) => Task.FromResult(Json(HttpStatusCode.BadGateway, padded))))));
        Assert.Equal("upload_failed", putFailure.ErrorCode);
        Assert.DoesNotContain(Token, putFailure.ErrorDescription);
        Assert.DoesNotContain("SESSION-SECRET-1", putFailure.ErrorDescription);

        var transport = await Upload(CreateClient(new DelegateHandler((_, _) => throw new HttpRequestException($"failed {Token} upload_id=SESSION-SECRET-1"))));
        Assert.Equal("transport_error", transport.ErrorCode);
        Assert.DoesNotContain(Token, transport.ErrorDescription);
    }

    [Fact]
    public async Task OversizedResponse_IsRejectedWithoutBeingBuffered()
    {
        var handler = new DelegateHandler(SessionThen(
            (_, _) => Task.FromResult(Json(HttpStatusCode.OK, new string('x', OutboundHttp.MaxResponseBytes + 1)))));

        var result = await Upload(CreateClient(handler));

        Assert.Equal(YouTubeErrorCodes.OutcomeUnknown, result.ErrorCode);
    }

    [Fact]
    public async Task RedirectedInit_IsAFailureNotFollowed()
    {
        var handler = new DelegateHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("https://evil.example.com/steal");
            return Task.FromResult(response);
        });

        var result = await Upload(CreateClient(handler));

        Assert.Equal(307, result.HttpStatus);
        Assert.False(result.Retryable);
        Assert.Equal([HttpMethod.Post], handler.Methods);
    }

    [Fact]
    public void SharedHandlerFactory_NeverFollowsRedirects()
    {
        using var handler = (SocketsHttpHandler)OutboundHttp.CreateNoRedirectHandler();
        Assert.False(handler.AllowAutoRedirect);
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("x&part=snippet")]
    [InlineData("../x")]
    [InlineData("")]
    public async Task StatusAdapter_RejectsAnInvalidVideoIdBeforeAnyCall(string id)
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{}")));
        var adapter = new YouTubePublishingStatusAdapter(
            new HttpClient(handler) { BaseAddress = new Uri("https://www.googleapis.com") },
            Microsoft.Extensions.Options.Options.Create(new YouTubeOptions { AccessToken = Token }));

        var snapshot = await adapter.GetStatusAsync(new PublishingStatusRequest("youtube", id), Ct);

        Assert.Equal(YouTubeErrorCodes.InvalidVideoId, snapshot.ErrorCode);
        Assert.Empty(handler.Methods);
    }

    [Fact]
    public async Task StatusAdapter_MapsTimeoutTransportAndUnreadableResponses()
    {
        var options = Microsoft.Extensions.Options.Options.Create(new YouTubeOptions { AccessToken = Token, RequestTimeoutSeconds = 1 });
        static YouTubePublishingStatusAdapter Adapter(HttpMessageHandler handler, IOptions<YouTubeOptions> options)
            => new(new HttpClient(handler) { BaseAddress = new Uri("https://www.googleapis.com") }, options);

        var timeout = await Adapter(new DelegateHandler((_, ct) => Hang(ct)), options)
            .GetStatusAsync(new PublishingStatusRequest("youtube", VideoId), Ct);
        Assert.Equal("request_timeout", timeout.ErrorCode);

        var transport = await Adapter(new DelegateHandler((_, _) => throw new HttpRequestException($"boom {Token}")), options)
            .GetStatusAsync(new PublishingStatusRequest("youtube", VideoId), Ct);
        Assert.Equal("transport_error", transport.ErrorCode);
        Assert.DoesNotContain(Token, transport.ErrorDescription);

        var unreadable = await Adapter(new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, "<html>"))), options)
            .GetStatusAsync(new PublishingStatusRequest("youtube", VideoId), Ct);
        Assert.Equal("invalid_provider_response", unreadable.ErrorCode);
    }
}
