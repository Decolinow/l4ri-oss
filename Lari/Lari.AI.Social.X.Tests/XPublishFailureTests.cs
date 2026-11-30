using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Lari.AI.Social.Domain;
using Lari.AI.Social.X.Configuration;
using Lari.AI.Social.X.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.X.Tests;

/// <summary>The stable error kinds, retryability and Retry-After of the X publish call.</summary>
public sealed class XPublishFailureTests
{
    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private static Task<PublishResult> Post(HttpMessageHandler handler)
    {
        var client = new XApiClient(
            new HttpClient(handler) { BaseAddress = new Uri("https://api.x.com") },
            Options.Create(new XOptions { BearerToken = "token", RequestTimeoutSeconds = 1 }));
        return client.PublishAsync(new PublishableContent("x", "hello", []), "idem-1", TestContext.Current.CancellationToken);
    }

    private static HttpMessageHandler Responding(HttpStatusCode status, Action<HttpResponseMessage>? configure = null)
        => new DelegateHandler((_, _) =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent("{\"title\":\"nope\"}", Encoding.UTF8, "application/json") };
            configure?.Invoke(response);
            return Task.FromResult(response);
        });

    [Theory]
    [InlineData(429, "rate_limited", true)]
    [InlineData(401, "unauthorized", false)]
    [InlineData(403, "forbidden", false)]
    [InlineData(400, "invalid_request", false)]
    [InlineData(500, "server_error", false)]
    [InlineData(503, "server_error", false)]
    public async Task A_status_maps_to_the_stable_code_and_retryability(int status, string code, bool retryable)
    {
        var result = await Post(Responding((HttpStatusCode)status));

        Assert.False(result.IsSuccess);
        Assert.Equal(code, result.ErrorCode);
        Assert.Equal(code, result.ErrorKind);
        Assert.Equal(retryable, result.Retryable);
        Assert.Equal(status, result.HttpStatus);
        Assert.StartsWith($"HTTP {status}", result.ErrorDescription, StringComparison.Ordinal);
        Assert.Contains("nope", result.ErrorDescription, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_429_with_retry_after_seconds_exposes_the_wait()
    {
        var result = await Post(Responding((HttpStatusCode)429, r => r.Headers.TryAddWithoutValidation("Retry-After", "42")));

        Assert.Equal(TimeSpan.FromSeconds(42), result.RetryAfter);
    }

    [Fact]
    public async Task A_429_with_retry_after_as_a_date_exposes_the_wait()
    {
        var result = await Post(Responding(
            (HttpStatusCode)429, r => r.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(5))));

        Assert.InRange(result.RetryAfter!.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task A_429_without_retry_after_uses_the_documented_x_rate_limit_reset_header()
    {
        var reset = DateTimeOffset.UtcNow.AddSeconds(120).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);

        var result = await Post(Responding((HttpStatusCode)429, r => r.Headers.TryAddWithoutValidation("x-rate-limit-reset", reset)));

        Assert.InRange(result.RetryAfter!.Value, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(121));
    }

    [Fact]
    public async Task A_429_with_no_wait_header_has_no_retry_after()
    {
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
        Assert.Equal(XErrorCodes.OutcomeUnknown, result.ErrorCode);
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
    public async Task A_2xx_without_a_valid_id_is_outcome_unknown()
    {
        var result = await Post(Responding(HttpStatusCode.Created));

        Assert.Equal("invalid_publish_response", result.ErrorCode);
        Assert.Equal(PublishErrorKinds.OutcomeUnknown, result.ErrorKind);
        Assert.False(result.Retryable);
    }
}
