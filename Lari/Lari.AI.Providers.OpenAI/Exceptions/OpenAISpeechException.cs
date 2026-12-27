using System.Net;

namespace Lari.AI.Providers.OpenAI.Exceptions;

/// <summary>What kind of failure the speech endpoint reported; it decides whether a retry can help.</summary>
public enum OpenAISpeechErrorCategory
{
    /// <summary>The request was refused as invalid (400, 413, 422). Permanent.</summary>
    InvalidRequest,

    /// <summary>The key is wrong or lacks permission (401, 403). Permanent.</summary>
    Unauthorized,

    /// <summary>The model, voice or route does not exist (404). Permanent.</summary>
    NotFound,

    /// <summary>The account has no quota left (429 with an insufficient-quota code). Permanent until the plan changes.</summary>
    QuotaExhausted,

    /// <summary>Too many requests (429). Retried after a delay.</summary>
    RateLimited,

    /// <summary>The service failed (5xx) or could not be reached. Never retried by the client: the call may already be billed.</summary>
    Unavailable,

    /// <summary>Anything else.</summary>
    Unknown
}

/// <summary>A failed speech call. The message never contains the API key.</summary>
public sealed class OpenAISpeechException : HttpRequestException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">Message; it must not contain the API key.</param>
    /// <param name="category">Failure category.</param>
    /// <param name="statusCode">HTTP status code of the answer, when there was one.</param>
    /// <param name="retryAfter">Delay requested by the server, when given.</param>
    /// <param name="isOutcomeUnknown">True when the request may have been processed and billed although no answer was received.</param>
    /// <param name="innerException">Underlying exception, if any.</param>
    public OpenAISpeechException(
        string message,
        OpenAISpeechErrorCategory category,
        HttpStatusCode? statusCode = null,
        TimeSpan? retryAfter = null,
        bool isOutcomeUnknown = false,
        Exception? innerException = null)
        : base(message, innerException, statusCode)
    {
        Category = category;
        RetryAfter = retryAfter;
        IsOutcomeUnknown = isOutcomeUnknown;
    }

    /// <summary>The failure category.</summary>
    public OpenAISpeechErrorCategory Category { get; }

    /// <summary>The delay the server asked for, when it sent one.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>
    /// True when the request may have been processed (and billed) but no usable answer was received, for example after a
    /// timeout or a 5xx answer. Such a call is never retried automatically.
    /// </summary>
    public bool IsOutcomeUnknown { get; }

    /// <summary>True when sending the same request again can succeed: a rate limit, or a failure with a known outcome.</summary>
    public bool IsRetryable
        => !IsOutcomeUnknown && Category is OpenAISpeechErrorCategory.RateLimited or OpenAISpeechErrorCategory.Unavailable;
}
