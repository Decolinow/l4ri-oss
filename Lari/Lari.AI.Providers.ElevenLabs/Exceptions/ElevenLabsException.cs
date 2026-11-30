using System.Net;

namespace Lari.AI.Providers.ElevenLabs.Exceptions;

/// <summary>What kind of failure ElevenLabs reported; it decides whether a retry can help.</summary>
public enum ElevenLabsErrorCategory
{
    /// <summary>The request was refused as invalid (400, 422). Permanent.</summary>
    InvalidRequest,

    /// <summary>The key is wrong or lacks permission (401, 403). Permanent.</summary>
    Unauthorized,

    /// <summary>The voice or resource does not exist (404). Permanent.</summary>
    NotFound,

    /// <summary>Too many requests or a conflicting concurrent request (429, 409). Retried after a delay.</summary>
    RateLimited,

    /// <summary>The service failed (5xx). Retried after a delay.</summary>
    Unavailable,

    /// <summary>Anything else.</summary>
    Unknown
}

/// <summary>A failed ElevenLabs call. The message never contains the API key.</summary>
public sealed class ElevenLabsException : HttpRequestException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">The message; it must not contain the API key.</param>
    /// <param name="category">What kind of failure it is.</param>
    /// <param name="statusCode">The HTTP status code of the answer, when there was one.</param>
    /// <param name="retryAfter">The delay ElevenLabs asked for, when it sent one.</param>
    /// <param name="isOutcomeUnknown">Whether the request may have been processed although no answer was received.</param>
    /// <param name="innerException">The underlying exception, if any.</param>
    public ElevenLabsException(
        string message,
        ElevenLabsErrorCategory category,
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
    public ElevenLabsErrorCategory Category { get; }

    /// <summary>The delay ElevenLabs asked for, when it sent one.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>
    /// True when the request may have been processed (and billed) but no answer was received, for example after a
    /// timeout. Such a call is never retried automatically.
    /// </summary>
    public bool IsOutcomeUnknown { get; }
}
