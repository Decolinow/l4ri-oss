using System.Net;
using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Providers.Fal.Exceptions;

/// <summary>What kind of failure fal reported; it decides whether a retry can help.</summary>
public enum FalErrorCategory
{
    /// <summary>The request was refused as invalid (400, 422). Permanent.</summary>
    InvalidRequest,

    /// <summary>The key is wrong or lacks permission (401, 403). Permanent.</summary>
    Unauthorized,

    /// <summary>The model or request does not exist (404). Permanent.</summary>
    NotFound,

    /// <summary>Too many requests (429). Retried after a delay.</summary>
    RateLimited,

    /// <summary>The service failed (5xx). Retried after a delay.</summary>
    Unavailable,

    /// <summary>Anything else.</summary>
    Unknown
}

/// <summary>A failed fal call. The message never contains the API key.</summary>
public sealed class FalException : HttpRequestException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">The message; it must not contain the API key.</param>
    /// <param name="category">What kind of failure it is.</param>
    /// <param name="statusCode">The HTTP status code of the answer, when there was one.</param>
    /// <param name="retryAfter">The delay fal asked for, when it sent one.</param>
    /// <param name="isOutcomeUnknown">Whether the request may have been processed although no answer was received.</param>
    /// <param name="innerException">The underlying exception, if any.</param>
    /// <param name="handle">The handle of a render already submitted when the failure happened, if any.</param>
    public FalException(
        string message,
        FalErrorCategory category,
        HttpStatusCode? statusCode = null,
        TimeSpan? retryAfter = null,
        bool isOutcomeUnknown = false,
        Exception? innerException = null,
        GenerationJobHandle? handle = null)
        : base(message, innerException, statusCode)
    {
        Category = category;
        RetryAfter = retryAfter;
        IsOutcomeUnknown = isOutcomeUnknown;
        Handle = handle;
    }

    /// <summary>The failure category.</summary>
    public FalErrorCategory Category { get; }

    /// <summary>The delay fal asked for, when it sent one.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>
    /// True when the request may have been processed (and billed) but no answer was received, for example after a
    /// timeout. Such a call is never retried automatically.
    /// </summary>
    public bool IsOutcomeUnknown { get; }

    /// <summary>
    /// The handle of a render that was already submitted when the failure happened. Keep it to check or fetch the
    /// render later instead of submitting it again.
    /// </summary>
    public GenerationJobHandle? Handle { get; internal set; }
}
