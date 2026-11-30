namespace Lari.AI.Distribution.Contracts;

/// <summary>Reply to a <see cref="ModuleInvocationRequest"/>: a capability-typed payload on success, or an error code and message.</summary>
/// <param name="CorrelationId">The correlation id of the request this answers.</param>
/// <param name="Success"><see langword="true"/> when the call succeeded; then <paramref name="Payload"/> holds the result and the error fields are <see langword="null"/>.</param>
/// <param name="Payload">Pre-serialized, capability-typed result (empty on failure).</param>
/// <param name="ErrorCode">A <see cref="DistributionErrorCode"/> value on failure; <see langword="null"/> on success.</param>
/// <param name="ErrorMessage">Human-readable failure message; <see langword="null"/> on success.</param>
public sealed record ModuleInvocationResponse(
    string CorrelationId,
    bool Success,
    ReadOnlyMemory<byte> Payload,
    string? ErrorCode,
    string? ErrorMessage)
{
    /// <summary>Builds a successful response.</summary>
    /// <param name="correlationId">The correlation id of the request.</param>
    /// <param name="payload">The serialized result.</param>
    /// <returns>A response with <c>Success</c> true and no error.</returns>
    public static ModuleInvocationResponse Ok(string correlationId, ReadOnlyMemory<byte> payload)
        => new(correlationId, Success: true, payload, ErrorCode: null, ErrorMessage: null);

    /// <summary>Builds a failed response with an empty payload.</summary>
    /// <param name="correlationId">The correlation id of the request.</param>
    /// <param name="errorCode">The error code, normally a <see cref="DistributionErrorCode"/> constant.</param>
    /// <param name="errorMessage">The human-readable message.</param>
    /// <returns>A response with <c>Success</c> false.</returns>
    public static ModuleInvocationResponse Failure(string correlationId, string errorCode, string errorMessage)
        => new(correlationId, Success: false, ReadOnlyMemory<byte>.Empty, errorCode, errorMessage);
}
