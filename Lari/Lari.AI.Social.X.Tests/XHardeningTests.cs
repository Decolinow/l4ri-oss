using System.Net;
using System.Text;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.X.Configuration;
using Lari.AI.Social.X.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Social.X.Tests;

/// <summary>Per-call deadlines, bounded responses, id validation, redaction and unknown-outcome posts for X.</summary>
public sealed class XHardeningTests
{
    private const string Token = "x-secret-bearer-token";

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

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<HttpResponseMessage> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    private static IOptions<XOptions> Opts() => Options.Create(new XOptions { BearerToken = Token, RequestTimeoutSeconds = 1 });

    private static XApiClient Client(HttpMessageHandler handler)
        => new(new HttpClient(handler) { BaseAddress = new Uri("https://api.x.com") }, Opts());

    private static XPublishingStatusAdapter Adapter(HttpMessageHandler handler)
        => new(new HttpClient(handler) { BaseAddress = new Uri("https://api.x.com") }, Opts());

    private static Task<PublishResult> Post(XApiClient client)
        => client.PublishAsync(new PublishableContent("x", "hello", []), "idem-1", Ct);

    [Fact]
    public async Task Post_ThatTimesOut_IsOutcomeUnknownAndNotRetryable()
    {
        var handler = new DelegateHandler((_, ct) => Hang(ct));

        var result = await Post(Client(handler));

        Assert.Equal(XErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Contains("may or may not", result.ErrorDescription);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Post_WithAnAmbiguousTransportFailure_IsOutcomeUnknown()
    {
        var result = await Post(Client(new DelegateHandler((_, _) => throw new HttpRequestException("reset"))));

        Assert.Equal(XErrorCodes.OutcomeUnknown, result.ErrorCode);
    }

    [Fact]
    public async Task Post_WhoseConnectionCouldNotBeOpened_IsAPlainTransportError()
    {
        var result = await Post(Client(new DelegateHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"))));

        Assert.Equal("transport_error", result.ErrorCode);
    }

    [Theory]
    [InlineData("""{"data":{"id":"../x"}}""")]
    [InlineData("""{"data":{}}""")]
    [InlineData("not json")]
    public async Task Post_WithAnInvalidResponse_IsANonRetryableFailure(string body)
    {
        var result = await Post(Client(new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.Created, body)))));

        Assert.Equal("invalid_publish_response", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Contains("may have been published", result.ErrorDescription);
    }

    [Fact]
    public async Task FailureText_RedactsTheTokenBeforeTruncation()
    {
        var padded = new string('x', 990) + Token + " Bearer " + Token;
        var http = await Post(Client(new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.Forbidden, padded)))));
        Assert.Equal(PublishErrorKinds.Forbidden, http.ErrorCode);
        Assert.Equal(403, http.HttpStatus);
        Assert.DoesNotContain(Token, http.ErrorDescription);
        Assert.True(http.ErrorDescription!.Length <= 1_000);

        var transport = await Post(Client(new DelegateHandler((_, _) => throw new HttpRequestException($"failed {Token}"))));
        Assert.DoesNotContain(Token, transport.ErrorDescription);
    }

    [Fact]
    public async Task RedirectedPost_IsAFailureNotFollowed()
    {
        var handler = new DelegateHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new Uri("https://evil.example.com/2/tweets");
            return Task.FromResult(response);
        });

        var result = await Post(Client(handler));

        Assert.Equal(307, result.HttpStatus);
        Assert.False(result.Retryable);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task OversizedResponse_IsRejectedWithoutBeingBuffered()
    {
        var result = await Post(Client(new DelegateHandler((_, _) =>
            Task.FromResult(Json(HttpStatusCode.OK, new string('x', OutboundHttp.MaxResponseBytes + 1))))));

        Assert.False(result.IsSuccess);
        Assert.Equal(XErrorCodes.OutcomeUnknown, result.ErrorCode);
    }

    [Theory]
    [InlineData("../2/users/me")]
    [InlineData("12 34")]
    [InlineData("12?x=1")]
    [InlineData("")]
    public async Task StatusAdapter_RejectsANonNumericPostIdBeforeAnyCall(string id)
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{}")));

        var snapshot = await Adapter(handler).GetStatusAsync(new PublishingStatusRequest("x", id), Ct);

        Assert.Equal(XErrorCodes.InvalidPostId, snapshot.ErrorCode);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task StatusAdapter_MapsTimeoutAndTransportFailures()
    {
        var timeout = await Adapter(new DelegateHandler((_, ct) => Hang(ct)))
            .GetStatusAsync(new PublishingStatusRequest("x", "123"), Ct);
        Assert.Equal("request_timeout", timeout.ErrorCode);

        var transport = await Adapter(new DelegateHandler((_, _) => throw new HttpRequestException($"boom {Token}")))
            .GetStatusAsync(new PublishingStatusRequest("x", "123"), Ct);
        Assert.Equal("transport_error", transport.ErrorCode);
        Assert.DoesNotContain(Token, transport.ErrorDescription);
    }
}
