using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Lari.AI.Social.Domain;
using Lari.AI.Social.LinkedIn.Configuration;
using Lari.AI.Social.LinkedIn.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.LinkedIn.Tests;

/// <summary>The stable error kinds, retryability and Retry-After of the LinkedIn publish call.</summary>
public sealed class LinkedInPublishFailureTests
{
    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private static Task<PublishResult> Post(HttpMessageHandler handler)
    {
        var client = new LinkedInApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.linkedin.com") },
            Options.Create(new LinkedInOptions { AccessToken = "token", AuthorUrn = "urn:li:organization:1", RequestTimeoutSeconds = 1 }));
        return client.PublishAsync(new PublishableContent("linkedin", "hello", []), "idem-1", TestContext.Current.CancellationToken);
    }

    private static HttpMessageHandler Responding(HttpStatusCode status, Action<HttpResponseMessage>? configure = null)
        => new DelegateHandler((_, _) =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent("{\"message\":\"nope\"}", Encoding.UTF8, "application/json") };
            configure?.Invoke(response);
            return Task.FromResult(response);
        });

    [Theory]
    [InlineData(429, "rate_limited", true)]
    [InlineData(401, "unauthorized", false)]
    [InlineData(403, "forbidden", false)]
    [InlineData(422, "invalid_request", false)]
    [InlineData(500, "server_error", false)]
    [InlineData(504, "server_error", false)]
    public async Task A_status_maps_to_the_stable_code_and_retryability(int status, string code, bool retryable)
    {
        var result = await Post(Responding((HttpStatusCode)status));

        Assert.False(result.IsSuccess);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(code, result.ErrorKind);
        Assert.Equal(retryable, result.Retryable);
        Assert.Equal(status, result.HttpStatus);
        Assert.StartsWith($"HTTP {status}", result.ErrorDescription, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_429_with_retry_after_exposes_the_wait_in_seconds_or_as_a_date()
    {
        var seconds = await Post(Responding((HttpStatusCode)429, r => r.Headers.TryAddWithoutValidation("Retry-After", "30")));
        var date = await Post(Responding(
            (HttpStatusCode)429, r => r.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(3))));

        Assert.Equal(TimeSpan.FromSeconds(30), seconds.RetryAfter);
        Assert.InRange(date.RetryAfter!.Value, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3));
        Assert.Null((await Post(Responding((HttpStatusCode)429))).RetryAfter);
    }

    [Fact]
    public async Task A_timeout_is_outcome_unknown_with_no_identifier_and_says_so()
    {
        var result = await Post(new DelegateHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        Assert.Equal(PublishErrorKinds.OutcomeUnknown, result.ErrorKind);
        Assert.Equal(LinkedInErrorCodes.OutcomeUnknown, result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Null(result.ReconciliationId);
        Assert.Contains("no identifier", result.ErrorDescription, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_connection_that_never_opened_is_a_retryable_transport_error()
    {
        var result = await Post(new DelegateHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused")));

        Assert.Equal("transport_error", result.ErrorCode);
        Assert.Equal(PublishErrorKinds.TransportError, result.ErrorKind);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task A_post_id_that_is_not_a_urn_is_outcome_unknown()
    {
        var result = await Post(new DelegateHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}") };
            response.Headers.Add("x-restli-id", "not-a-urn");
            return Task.FromResult(response);
        }));

        Assert.Equal("invalid_publish_response", result.ErrorCode);
        Assert.Equal(PublishErrorKinds.OutcomeUnknown, result.ErrorKind);
    }
}
