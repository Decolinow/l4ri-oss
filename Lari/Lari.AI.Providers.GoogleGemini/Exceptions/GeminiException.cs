using System.Net;
using Lari.AI.Core.Generation.Domain;

namespace Lari.AI.Providers.GoogleGemini.Exceptions;

/// <summary>Stable failure codes of the <c>google-gemini-media</c> module. Callers match on these, never on message text.</summary>
public static class GeminiErrorCodes
{
    /// <summary>The service refused the prompt or a reference, or blocked the output, for safety. Permanent: never retried and never worked around.</summary>
    public const string SafetyBlocked = "safety_blocked";

    /// <summary>A quota or rate limit answered 429. Retryable later; the module never switches provider on its own.</summary>
    public const string QuotaRejected = "quota_rejected";

    /// <summary>The service refused the request as invalid (400, 422). Permanent.</summary>
    public const string InvalidRequest = "invalid_request";

    /// <summary>The key is wrong, lacks permission or is not a paid-plan key (401, 403). Permanent.</summary>
    public const string Unauthorized = "unauthorized";

    /// <summary>The model or interaction does not exist (404). Permanent.</summary>
    public const string NotFound = "not_found";

    /// <summary>The service failed (5xx) or could not be reached before a connection existed. Retryable.</summary>
    public const string Unavailable = "unavailable";

    /// <summary>The call may have been processed and billed but no usable answer arrived. Never retried automatically.</summary>
    public const string OutcomeUnknown = "outcome_unknown";

    /// <summary>The answer was not what the API contract describes (malformed JSON, no id, an invalid file).</summary>
    public const string InvalidResponse = "invalid_response";

    /// <summary>An answer or a file was larger than the configured cap.</summary>
    public const string ResponseTooLarge = "response_too_large";

    /// <summary>The service answered with a redirect, which is never followed because the key would travel with it.</summary>
    public const string RedirectRefused = "redirect_refused";

    /// <summary>The call succeeded but returned no image or video, for example a text-only answer.</summary>
    public const string NoOutput = "no_output";

    /// <summary>A render ended without a result and without a safety reason.</summary>
    public const string GenerationFailed = "generation_failed";
}

/// <summary>What kind of failure the service reported.</summary>
public enum GeminiErrorCategory
{
    /// <summary>The service refused the request as invalid (HTTP 400 or 422).</summary>
    InvalidRequest,
    /// <summary>The key is wrong or lacks permission (HTTP 401 or 403).</summary>
    Unauthorized,
    /// <summary>The model or interaction does not exist (HTTP 404).</summary>
    NotFound,
    /// <summary>The prompt, a reference or the output was blocked for safety. Permanent.</summary>
    SafetyBlocked,
    /// <summary>A quota or rate limit answered HTTP 429. Retryable.</summary>
    QuotaRejected,
    /// <summary>The service failed (5xx) or could not be reached before a connection existed. Retryable.</summary>
    Unavailable,
    /// <summary>The call may have been processed and billed but no usable answer arrived (for example a timeout). Never retried automatically.</summary>
    OutcomeUnknown,
    /// <summary>The answer did not follow the API contract (malformed JSON, missing id, invalid file).</summary>
    InvalidResponse,
    /// <summary>An answer or a downloaded file exceeded the configured size cap.</summary>
    ResponseTooLarge,
    /// <summary>The service answered with a redirect, which is never followed.</summary>
    RedirectRefused,
    /// <summary>The call succeeded but returned no image or video.</summary>
    NoOutput,
    /// <summary>A render ended without a result and without a safety reason.</summary>
    GenerationFailed
}

/// <summary>A failed call of the Gemini API. The message never contains the API key.</summary>
public sealed class GeminiException : HttpRequestException
{
    /// <summary>Creates the exception; <see cref="Code"/> is derived from <paramref name="category"/>.</summary>
    /// <param name="category">Failure category.</param>
    /// <param name="message">Message; it must not contain the API key.</param>
    /// <param name="statusCode">HTTP status code of the answer, when there was one.</param>
    /// <param name="retryAfter">Delay requested by the service, when given.</param>
    /// <param name="isOutcomeUnknown">True when the request may have been processed and billed although no usable answer was received.</param>
    /// <param name="innerException">Underlying exception, if any.</param>
    /// <param name="handle">Handle of a render that was already submitted when the failure happened.</param>
    public GeminiException(
        GeminiErrorCategory category,
        string message,
        HttpStatusCode? statusCode = null,
        TimeSpan? retryAfter = null,
        bool isOutcomeUnknown = false,
        Exception? innerException = null,
        GenerationJobHandle? handle = null)
        : base(message, innerException, statusCode)
    {
        Category = category;
        Code = CodeOf(category);
        RetryAfter = retryAfter;
        IsOutcomeUnknown = isOutcomeUnknown;
        Handle = handle;
    }

    /// <summary>The failure category.</summary>
    public GeminiErrorCategory Category { get; }

    /// <summary>The stable failure code, one of <see cref="GeminiErrorCodes"/>.</summary>
    public string Code { get; }

    /// <summary>The delay the service asked for, when it sent one.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>
    /// True when the request may have been processed (and billed) but no usable answer was received, for example after a
    /// timeout. Such a call is never retried automatically. The service documents no idempotency key, so a render that
    /// timed out without a handle cannot be found again.
    /// </summary>
    public bool IsOutcomeUnknown { get; }

    /// <summary>True when asking again later can succeed: a quota or server answer that is not an unknown outcome.</summary>
    public bool IsRetryable => !IsOutcomeUnknown && Category is GeminiErrorCategory.QuotaRejected or GeminiErrorCategory.Unavailable;

    /// <summary>
    /// The images, with their usage, that a request for several images had already received (and been billed for) when a later one failed;
    /// <c>null</c> when the failure came before any image. The host records the usage of these images and may still show them.
    /// </summary>
    public ImageGenerationResult? PartialResult { get; internal set; }

    /// <summary>The handle of a render that was already submitted when the failure happened. Keep it to check the render again instead of submitting a new one.</summary>
    public GenerationJobHandle? Handle { get; internal set; }

    private static string CodeOf(GeminiErrorCategory category)
        => category switch
            {
                GeminiErrorCategory.InvalidRequest => GeminiErrorCodes.InvalidRequest,
                GeminiErrorCategory.Unauthorized => GeminiErrorCodes.Unauthorized,
                GeminiErrorCategory.NotFound => GeminiErrorCodes.NotFound,
                GeminiErrorCategory.SafetyBlocked => GeminiErrorCodes.SafetyBlocked,
                GeminiErrorCategory.QuotaRejected => GeminiErrorCodes.QuotaRejected,
                GeminiErrorCategory.Unavailable => GeminiErrorCodes.Unavailable,
                GeminiErrorCategory.OutcomeUnknown => GeminiErrorCodes.OutcomeUnknown,
                GeminiErrorCategory.InvalidResponse => GeminiErrorCodes.InvalidResponse,
                GeminiErrorCategory.ResponseTooLarge => GeminiErrorCodes.ResponseTooLarge,
                GeminiErrorCategory.RedirectRefused => GeminiErrorCodes.RedirectRefused,
                GeminiErrorCategory.NoOutput => GeminiErrorCodes.NoOutput,
                _ => GeminiErrorCodes.GenerationFailed
            };
}
