using System.Net;
using System.Net.Http.Headers;
using Lari.AI.Social.Application;
using Lari.AI.Social.Domain;
using Xunit;

namespace Lari.AI.Social.Tests.Application;

public sealed class PublishFailuresTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(429, PublishErrorKinds.RateLimited, true)]
    [InlineData(401, PublishErrorKinds.Unauthorized, false)]
    [InlineData(403, PublishErrorKinds.Forbidden, false)]
    [InlineData(400, PublishErrorKinds.InvalidRequest, false)]
    [InlineData(404, PublishErrorKinds.InvalidRequest, false)]
    [InlineData(409, PublishErrorKinds.InvalidRequest, false)]
    [InlineData(302, PublishErrorKinds.InvalidRequest, false)]
    public void Status_maps_to_the_stable_kind_and_retryability(int status, string kind, bool retryable)
    {
        var result = PublishFailures.FromHttp((HttpStatusCode)status, "body");

        Assert.False(result.IsSuccess);
        Assert.Equal(kind, result.ErrorKind);
        Assert.Equal(kind, result.ErrorCode);
        Assert.Equal(retryable, result.Retryable);
        Assert.Equal(status, result.HttpStatus);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(408)]
    public void Server_errors_are_retryable_only_when_the_adapter_says_a_repeat_cannot_duplicate(int status)
    {
        Assert.False(PublishFailures.FromHttp((HttpStatusCode)status, "x").Retryable);
        Assert.True(PublishFailures.FromHttp((HttpStatusCode)status, "x", serverErrorRetryable: true).Retryable);
        Assert.Equal(PublishErrorKinds.ServerError, PublishFailures.FromHttp((HttpStatusCode)status, "x").ErrorKind);
    }

    [Fact]
    public void The_description_keeps_the_status_text()
    {
        Assert.Equal("HTTP 429: slow down", PublishFailures.FromHttp((HttpStatusCode)429, "slow down").ErrorDescription);
        Assert.Equal("HTTP 503", PublishFailures.FromHttp((HttpStatusCode)503, "").ErrorDescription);
    }

    [Fact]
    public void A_platform_code_replaces_the_default_code_and_keeps_the_kind()
    {
        var result = PublishFailures.FromHttp((HttpStatusCode)429, "x", code: "facebook_rate_limited", retryable: true);

        Assert.Equal("facebook_rate_limited", result.ErrorCode);
        Assert.Equal(PublishErrorKinds.RateLimited, result.ErrorKind);
    }

    [Fact]
    public void Retry_after_in_seconds_is_read()
    {
        using var message = new HttpResponseMessage();
        message.Headers.TryAddWithoutValidation("Retry-After", "17");

        Assert.Equal(TimeSpan.FromSeconds(17), PublishFailures.ReadRetryAfter(message.Headers, Now));
        Assert.Equal(TimeSpan.FromSeconds(17), PublishFailures.FromHttp((HttpStatusCode)429, "x", message.Headers).RetryAfter);
    }

    [Fact]
    public void Retry_after_as_a_date_is_the_wait_from_now_and_never_negative()
    {
        using var future = new HttpResponseMessage();
        future.Headers.RetryAfter = new RetryConditionHeaderValue(Now.AddMinutes(2));
        using var past = new HttpResponseMessage();
        past.Headers.RetryAfter = new RetryConditionHeaderValue(Now.AddMinutes(-2));

        Assert.Equal(TimeSpan.FromMinutes(2), PublishFailures.ReadRetryAfter(future.Headers, Now));
        Assert.Equal(TimeSpan.Zero, PublishFailures.ReadRetryAfter(past.Headers, Now));
    }

    [Fact]
    public void Retry_after_is_null_when_absent_or_unreadable()
    {
        using var none = new HttpResponseMessage();
        using var junk = new HttpResponseMessage();
        junk.Headers.TryAddWithoutValidation("Retry-After", "soon");

        Assert.Null(PublishFailures.ReadRetryAfter(none.Headers, Now));
        Assert.Null(PublishFailures.ReadRetryAfter(junk.Headers, Now));
        Assert.Null(PublishFailures.ReadRetryAfter(null, Now));
    }

    [Fact]
    public void A_reset_epoch_header_is_the_wait_until_that_instant()
    {
        using var message = new HttpResponseMessage();
        message.Headers.TryAddWithoutValidation("x-rate-limit-reset", Now.AddSeconds(90).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(TimeSpan.FromSeconds(90), PublishFailures.ReadResetEpoch(message.Headers, "x-rate-limit-reset", Now));
        Assert.Null(PublishFailures.ReadResetEpoch(message.Headers, "x-other", Now));
    }

    [Fact]
    public void Outcome_unknown_is_never_retryable_and_carries_the_identifier_or_says_there_is_none()
    {
        var withId = PublishFailures.OutcomeUnknown("x_outcome_unknown", "Did not complete.", "pub-1");
        var without = PublishFailures.OutcomeUnknown("x_outcome_unknown", "Did not complete.");

        Assert.Equal(PublishErrorKinds.OutcomeUnknown, withId.ErrorKind);
        Assert.False(withId.Retryable);
        Assert.Equal("pub-1", withId.ReconciliationId);
        Assert.Equal("Did not complete.", withId.ErrorDescription);
        Assert.Null(without.ReconciliationId);
        Assert.Contains("no identifier", without.ErrorDescription, StringComparison.Ordinal);
    }

    [Fact]
    public void New_members_default_so_an_existing_result_is_unchanged()
    {
        var result = PublishResult.Failure("empty_caption", "A post must contain text.");

        Assert.Null(result.ErrorKind);
        Assert.Null(result.RetryAfter);
        Assert.Null(result.HttpStatus);
        Assert.Null(result.ReconciliationId);
        Assert.False(result.Retryable);
    }
}
