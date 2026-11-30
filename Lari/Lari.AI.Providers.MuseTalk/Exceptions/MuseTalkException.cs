namespace Lari.AI.Providers.MuseTalk.Exceptions;

/// <summary>A failed call to the local MuseTalk service, or a job the service reported as failed or cancelled.</summary>
/// <param name="message">The message.</param>
/// <param name="errorCode">The failure code: the code the service reported, or one of <c>timeout</c>, <c>service_unavailable</c>, <c>gpu_unavailable</c>, <c>service_error</c>, <c>invalid_service_response</c>, <c>result_too_large</c>, <c>invalid_result</c>, <c>inference_failed</c>, <c>cancelled</c>, <c>job_still_processing</c>.</param>
/// <param name="retryable">Whether the same request can succeed when repeated later.</param>
/// <param name="innerException">The underlying exception, if any.</param>
/// <param name="providerRequestId">The service job id when the failure belongs to a submitted job.</param>
public sealed class MuseTalkException(
    string message,
    string errorCode,
    bool retryable = false,
    Exception? innerException = null,
    string? providerRequestId = null)
    : Exception(message, innerException)
{
    /// <summary>A short machine-readable failure code; see the <c>errorCode</c> parameter of the constructor for the values the client produces.</summary>
    public string ErrorCode { get; } = errorCode;
    /// <summary>True when repeating the request later can succeed (timeout, service unreachable, 408, 429, 502, 503, 504, or a job still processing).</summary>
    public bool Retryable { get; } = retryable;
    /// <summary>The id of the service job the failure belongs to, or <see langword="null"/> when no job was involved.</summary>
    public string? ProviderRequestId { get; } = providerRequestId;
}
