using System.Net;
using System.Text;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Lari.AI.Social.LinkedIn.Configuration;
using Lari.AI.Social.LinkedIn.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;
using Lari.AI.Core.Shared.Http;

namespace Lari.AI.Social.LinkedIn.Tests;

/// <summary>Per-call deadlines, bounded responses, id validation, redaction and unknown-outcome posts for LinkedIn.</summary>
public sealed class LinkedInHardeningTests
{
    private const string Token = "li-secret-access-token";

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

    private static async Task<HttpResponseMessage> Hang(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage(HttpStatusCode.OK);
    }

    private static IOptions<LinkedInOptions> Opts() => Options.Create(new LinkedInOptions
    {
        AccessToken = Token,
        AuthorUrn = "urn:li:organization:1",
        RequestTimeoutSeconds = 1,
    });

    private static LinkedInApiClient Client(HttpMessageHandler handler)
        => new(new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com") }, Opts());

    private static LinkedInPublishingStatusAdapter Adapter(HttpMessageHandler handler)
        => new(new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com") }, Opts());

    private static Task<PublishResult> Post(LinkedInApiClient client)
        => client.PublishAsync(new PublishableContent("linkedin", "hello", []), "idem-1", Ct);

    private static HttpResponseMessage Created(string? id)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}") };
        if (id is not null)
        {
            response.Headers.Add("x-restli-id", id);
        }

        return response;
    }

    [Fact]
    public async Task Post_ThatTimesOut_IsOutcomeUnknownAndNotRetryable()
    {
        var handler = new DelegateHandler((_, ct) => Hang(ct));

        var result = await Post(Client(handler));

        Assert.Equal(LinkedInErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Contains("may or may not", result.ErrorDescription);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Post_WithAnAmbiguousTransportFailure_IsOutcomeUnknown()
    {
        var result = await Post(Client(new DelegateHandler((_, _) => throw new HttpRequestException("reset"))));

        Assert.Equal(LinkedInErrorCodes.OutcomeUnknown, result.ErrorCode);
    }

    [Fact]
    public async Task Post_WhoseConnectionCouldNotBeOpened_IsAPlainTransportError()
    {
        var result = await Post(Client(new DelegateHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"))));

        Assert.Equal("transport_error", result.ErrorCode);
    }

    [Fact]
    public async Task Post_ReturnsTheShareUrnAndFallsBackToTheKeyWithoutTheHeader()
    {
        var withHeader = await Post(Client(new DelegateHandler((_, _) => Task.FromResult(Created("urn:li:share:123")))));
        Assert.Equal("urn:li:share:123", withHeader.ExternalPostId);

        var without = await Post(Client(new DelegateHandler((_, _) => Task.FromResult(Created(null)))));
        Assert.Equal("idem-1", without.ExternalPostId);
    }

    [Fact]
    public async Task Post_WithAnInvalidReturnedId_IsANonRetryableFailure()
    {
        var result = await Post(Client(new DelegateHandler((_, _) => Task.FromResult(Created("../x")))));

        Assert.Equal("invalid_publish_response", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Contains("may have been published", result.ErrorDescription);
    }

    [Fact]
    public async Task FailureText_RedactsTheTokenBeforeTruncation()
    {
        var padded = new string('x', 990) + Token + " Bearer " + Token;
        var http = await Post(Client(new DelegateHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(padded, Encoding.UTF8) }))));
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
            response.Headers.Location = new Uri("https://evil.example.com/v2/ugcPosts");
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
        var result = await Post(Client(new DelegateHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', OutboundHttp.MaxResponseBytes + 1)) }))));

        Assert.False(result.IsSuccess);
        Assert.Equal(LinkedInErrorCodes.OutcomeUnknown, result.ErrorCode);
    }

    [Theory]
    [InlineData("../v2/me")]
    [InlineData("urn:li:share:12 3")]
    [InlineData("urn:li:person:1")]
    [InlineData("123")]
    [InlineData("")]
    public async Task StatusAdapter_RejectsAnInvalidPostUrnBeforeAnyCall(string id)
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

        var snapshot = await Adapter(handler).GetStatusAsync(new PublishingStatusRequest("linkedin", id), Ct);

        Assert.Equal(LinkedInErrorCodes.InvalidPostId, snapshot.ErrorCode);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("urn:li:share:123")]
    [InlineData("urn:li:ugcPost:456")]
    public async Task StatusAdapter_AcceptsShareAndUgcPostUrns(string id)
    {
        var snapshot = await Adapter(new DelegateHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))))
            .GetStatusAsync(new PublishingStatusRequest("linkedin", id), Ct);

        Assert.Equal(PublishingRemoteStatus.Published, snapshot.Status);
    }

    [Fact]
    public async Task StatusAdapter_MapsTimeoutAndTransportFailures()
    {
        var timeout = await Adapter(new DelegateHandler((_, ct) => Hang(ct)))
            .GetStatusAsync(new PublishingStatusRequest("linkedin", "urn:li:share:1"), Ct);
        Assert.Equal("request_timeout", timeout.ErrorCode);

        var transport = await Adapter(new DelegateHandler((_, _) => throw new HttpRequestException($"boom {Token}")))
            .GetStatusAsync(new PublishingStatusRequest("linkedin", "urn:li:share:1"), Ct);
        Assert.Equal("transport_error", transport.ErrorCode);
        Assert.DoesNotContain(Token, transport.ErrorDescription);
    }
}
