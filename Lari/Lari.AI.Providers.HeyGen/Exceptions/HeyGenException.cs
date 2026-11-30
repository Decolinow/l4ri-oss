using System.Net;
using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Providers.HeyGen.Exceptions;

/// <summary>What kind of failure HeyGen reported; it decides whether a retry can help.</summary>
public enum HeyGenErrorCategory
{
    /// <summary>The request was refused as invalid (400, 422). Permanent.</summary>
    InvalidRequest,

    /// <summary>The key is wrong or lacks permission (401, 403). Permanent.</summary>
    Unauthorized,

    /// <summary>The resource does not exist (404). Permanent.</summary>
    NotFound,

    /// <summary>A conflict that waiting does not solve, for example a reused idempotency key with another body (409). Permanent.</summary>
    Conflict,

    /// <summary>A resource is still processing or the same idempotency key is still running (409). Retried after a delay.</summary>
    NotReady,

    /// <summary>Too many requests (429). Retried after a delay.</summary>
    RateLimited,

    /// <summary>A usage quota is used up (429 <c>quota_exceeded</c>). Permanent until the quota resets.</summary>
    QuotaExceeded,

    /// <summary>The service failed (5xx). Retried after a delay.</summary>
    Unavailable,

    /// <summary>Anything else.</summary>
    Unknown
}

/// <summary>A failed HeyGen call. The message never contains the API key.</summary>
public sealed class HeyGenException : HttpRequestException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">The message; it must not contain the API key.</param>
    /// <param name="category">What kind of failure it is.</param>
    /// <param name="statusCode">The HTTP status code of the answer, when there was one.</param>
    /// <param name="errorCode">The provider's <c>error.code</c>, when it sent one.</param>
    /// <param name="retryAfter">The delay HeyGen asked for, when it sent one.</param>
    /// <param name="isOutcomeUnknown">Whether the request may have been processed although no answer was received.</param>
    /// <param name="innerException">The underlying exception, if any.</param>
    /// <param name="handle">The handle of a video already submitted when the failure happened, if any.</param>
    public HeyGenException(
        string message,
        HeyGenErrorCategory category,
        HttpStatusCode? statusCode = null,
        string? errorCode = null,
        TimeSpan? retryAfter = null,
        bool isOutcomeUnknown = false,
        Exception? innerException = null,
        GenerationJobHandle? handle = null)
        : base(message, innerException, statusCode)
    {
        Category = category;
        ErrorCode = errorCode;
        RetryAfter = retryAfter;
        IsOutcomeUnknown = isOutcomeUnknown;
        Handle = handle;
    }

    /// <summary>The failure category.</summary>
    public HeyGenErrorCategory Category { get; }

    /// <summary>The provider's <c>error.code</c>, for example <c>invalid_parameter</c>.</summary>
    public string? ErrorCode { get; }

    /// <summary>The delay HeyGen asked for, when it sent one.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>
    /// True when the request may have been processed (and billed) but no answer was received, for example after a
    /// timeout.
    /// </summary>
    public bool IsOutcomeUnknown { get; }

    /// <summary>
    /// The handle of a video that was already submitted when the failure happened. Keep it to check or fetch the
    /// video later instead of submitting it again.
    /// </summary>
    public GenerationJobHandle? Handle { get; internal set; }
}
