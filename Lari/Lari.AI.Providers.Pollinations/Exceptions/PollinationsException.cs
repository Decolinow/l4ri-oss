using System.Net;

namespace Lari.AI.Providers.Pollinations.Exceptions;

/// <summary>Classification of a failed Pollinations HTTP call, derived from the response status code.</summary>
public enum PollinationsErrorCategory
{
    /// <summary>HTTP 401 or 403: the key is missing, invalid or not permitted.</summary>
    Unauthorized,
    /// <summary>HTTP 429: too many requests.</summary>
    RateLimited,
    /// <summary>HTTP 402: the account has no remaining budget for the request.</summary>
    BudgetExceeded,
    /// <summary>HTTP 400 or 422: the request was rejected as malformed or unsupported.</summary>
    InvalidRequest,
    /// <summary>HTTP 502, 503 or 504: the model or the gateway is unavailable.</summary>
    ModelUnavailable,
    /// <summary>Any other failure status.</summary>
    InternalError,
    /// <summary>The request is longer than the model's context window (HTTP 413, or a 400 that says so).</summary>
    ContextLimitExceeded
}

/// <summary>A failed Pollinations HTTP call: the status code is the base <see cref="HttpRequestException.StatusCode"/>, the message holds the provider detail truncated to 500 characters.</summary>
public sealed class PollinationsException : HttpRequestException
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">Error message, already including the bounded provider detail.</param>
    /// <param name="statusCode">HTTP status code of the response.</param>
    /// <param name="category">Classification of <paramref name="statusCode"/>.</param>
    /// <param name="retryAfter">Delay requested by the <c>Retry-After</c> header, when present.</param>
    public PollinationsException(
        string message,
        HttpStatusCode statusCode,
        PollinationsErrorCategory category,
        TimeSpan? retryAfter = null)
        : base(message, null, statusCode)
    {
        Category = category;
        RetryAfter = retryAfter;
    }

    /// <summary>Classification of the failure (see <see cref="PollinationsErrorCategory"/>).</summary>
    public PollinationsErrorCategory Category { get; }
    /// <summary>Delay requested by the response <c>Retry-After</c> header (seconds or date), or <see langword="null"/> when absent.</summary>
    public TimeSpan? RetryAfter { get; }
}
