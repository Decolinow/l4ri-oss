using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Lari.AI.Social.Domain;

namespace Lari.AI.Social.Application;

/// <summary>
/// The one mapping from an HTTP status or a transport failure to a <see cref="PublishResult"/> that every publishing
/// adapter uses. It sets <see cref="PublishResult.ErrorKind"/>, <see cref="PublishResult.Retryable"/>,
/// <see cref="PublishResult.RetryAfter"/> and <see cref="PublishResult.HttpStatus"/>, and keeps the HTTP status in the
/// description so a person reading the text still sees it.
/// </summary>
public static class PublishFailures
{
    /// <summary>The longest description a failure carries; a longer text is cut.</summary>
    public const int MaxDescriptionLength = 1_000;

    /// <summary>The kind of an HTTP status: 429, 401, 403, 408 and 5xx have their own, every other status is <see cref="PublishErrorKinds.InvalidRequest"/>.</summary>
    public static string KindForStatus(int status) => status switch
    {
        429 => PublishErrorKinds.RateLimited,
        401 => PublishErrorKinds.Unauthorized,
        403 => PublishErrorKinds.Forbidden,
        408 => PublishErrorKinds.ServerError,
        >= 500 => PublishErrorKinds.ServerError,
        _ => PublishErrorKinds.InvalidRequest
    };

    /// <summary>
    /// Whether a status allows repeating the same publish: always for 429, never for 401, 403 and other 4xx, and for 408
    /// and 5xx only when <paramref name="serverErrorRetryable"/> says the adapter cannot create a duplicate by retrying.
    /// A 3xx is never retryable (a redirect is not followed).
    /// </summary>
    public static bool IsRetryable(int status, bool serverErrorRetryable) => status switch
    {
        429 => true,
        408 or >= 500 => serverErrorRetryable,
        _ => false
    };

    /// <summary>
    /// A failure for an HTTP response. <paramref name="code"/> defaults to the kind; pass a platform code to keep it more
    /// specific. <paramref name="text"/> must already be free of credentials. The description is
    /// <c>HTTP {status}: {text}</c>, so the old numeric status text is still in the message.
    /// </summary>
    public static PublishResult FromHttp(
        HttpStatusCode status,
        string? text,
        HttpResponseHeaders? headers = null,
        bool serverErrorRetryable = false,
        string? code = null,
        bool? retryable = null,
        string? reconciliationId = null,
        DateTimeOffset? now = null)
    {
        var number = (int)status;
        var kind = KindForStatus(number);
        var description = string.IsNullOrWhiteSpace(text)
            ? string.Create(CultureInfo.InvariantCulture, $"HTTP {number}")
            : string.Create(CultureInfo.InvariantCulture, $"HTTP {number}: {text}");
        if (description.Length > MaxDescriptionLength)
        {
            description = description[..MaxDescriptionLength];
        }

        return PublishResult.Failure(
            code ?? kind,
            description,
            retryable ?? IsRetryable(number, serverErrorRetryable),
            kind,
            ReadRetryAfter(headers, now),
            number,
            reconciliationId);
    }

    /// <summary>
    /// A failure for a request that certainly did not leave (<see cref="PublishErrorKinds.TransportError"/>). The post
    /// was not created, so repeating the publish is safe when <paramref name="retryable"/> is true.
    /// </summary>
    public static PublishResult Transport(string text, bool retryable = false, string? code = null)
        => PublishResult.Failure(code ?? PublishErrorKinds.TransportError, text, retryable, PublishErrorKinds.TransportError);

    /// <summary>
    /// A failure for a request that may have reached the platform (timeout, reset or truncated answer). It is never
    /// retryable. When the platform returned an identifier before the failure, pass it as
    /// <paramref name="reconciliationId"/>; otherwise the description says that none is available.
    /// </summary>
    public static PublishResult OutcomeUnknown(string code, string text, string? reconciliationId = null)
        => PublishResult.Failure(
            code,
            reconciliationId is null ? text + " The platform returned no identifier, so the post has to be looked up on the account." : text,
            retryable: false,
            PublishErrorKinds.OutcomeUnknown,
            reconciliationId: reconciliationId);

    /// <summary>
    /// The wait the platform asked for in <c>Retry-After</c> (a number of seconds or an HTTP date), or null when the header
    /// is absent or not understood. A date in the past is zero.
    /// </summary>
    public static TimeSpan? ReadRetryAfter(HttpResponseHeaders? headers, DateTimeOffset? now = null)
    {
        var value = headers?.RetryAfter;
        if (value is null)
        {
            return null;
        }

        if (value.Delta is { } delta)
        {
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        if (value.Date is { } date)
        {
            var wait = date - (now ?? DateTimeOffset.UtcNow);
            return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        }

        return null;
    }

    /// <summary>
    /// The wait until the instant a platform names in a header of Unix seconds (X sends <c>x-rate-limit-reset</c>), or null
    /// when the header is absent or not a number.
    /// </summary>
    public static TimeSpan? ReadResetEpoch(HttpResponseHeaders? headers, string headerName, DateTimeOffset? now = null)
    {
        if (headers is null
            || !headers.TryGetValues(headerName, out var values)
            || !long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || seconds <= 0
            || seconds > 253_402_300_799L)
        {
            return null;
        }

        var wait = DateTimeOffset.FromUnixTimeSeconds(seconds) - (now ?? DateTimeOffset.UtcNow);
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }
}
