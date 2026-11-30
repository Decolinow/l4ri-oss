namespace Lari.AI.Social.Domain;

/// <summary>
/// Result of a single <see cref="Lari.AI.Social.Ports.IContentPublisher.PublishAsync"/>
/// attempt. Mirrors the success/failure shape of the channel module's <c>OutboundSendResult</c>.
/// </summary>
/// <param name="IsSuccess">True when the platform accepted the post.</param>
/// <param name="ExternalPostId">The id of the post; set only on success.</param>
/// <param name="ErrorCode">
/// The specific failure code. It is one of the <see cref="PublishErrorKinds"/> values for a failure that is only an HTTP
/// status or a transport problem, and a more specific platform code (for example <c>facebook_rate_limited</c>) when the
/// adapter knows one. Read <see cref="ErrorKind"/> for the uniform class.
/// </param>
/// <param name="ErrorDescription">A bounded text without credentials. For an HTTP failure it starts with the status, for example <c>HTTP 429</c>.</param>
/// <param name="Retryable">True when repeating the same publish with the same key is safe and may succeed.</param>
/// <param name="ErrorKind">
/// The uniform class of an HTTP or transport failure, one of the <see cref="PublishErrorKinds"/> values, or null when the
/// failure is neither (a validation or configuration failure such as <c>empty_caption</c>).
/// </param>
/// <param name="RetryAfter">How long the platform asked the caller to wait (the <c>Retry-After</c> header, in seconds or as a date), or null.</param>
/// <param name="HttpStatus">The HTTP status of the failing response, or null when there was none.</param>
/// <param name="ReconciliationId">
/// An identifier the platform returned before the failure, which the status adapter can read: pass it as
/// <see cref="PublishingStatusRequest.ExternalPostId"/> to learn whether the post exists. Null when the platform returned
/// none, in which case the post has to be looked up on the account. It is never a post id to store as published.
/// </param>
public sealed record PublishResult(
    bool IsSuccess,
    string? ExternalPostId = null,
    string? ErrorCode = null,
    string? ErrorDescription = null,
    bool Retryable = false,
    string? ErrorKind = null,
    TimeSpan? RetryAfter = null,
    int? HttpStatus = null,
    string? ReconciliationId = null)
{
    /// <summary>Creates a successful result.</summary>
    /// <param name="externalPostId">The id of the published post.</param>
    /// <returns>A result with <see cref="IsSuccess"/> set and the post id.</returns>
    public static PublishResult Success(string externalPostId)
        => new(true, externalPostId);

    /// <summary>Creates a failed result without the uniform class or hints; see the longer overload for those.</summary>
    /// <param name="errorCode">The failure code.</param>
    /// <param name="errorDescription">A text without credentials.</param>
    /// <param name="retryable">True when repeating the same publish is safe and may succeed.</param>
    /// <returns>A failed result.</returns>
    public static PublishResult Failure(string? errorCode, string errorDescription, bool retryable = false)
        => new(false, null, errorCode, errorDescription, retryable);

    /// <summary>A failure with the uniform class and the optional hints of this contract.</summary>
    public static PublishResult Failure(
        string? errorCode,
        string errorDescription,
        bool retryable,
        string? errorKind,
        TimeSpan? retryAfter = null,
        int? httpStatus = null,
        string? reconciliationId = null)
        => new(false, null, errorCode, errorDescription, retryable, errorKind, retryAfter, httpStatus, reconciliationId);
}

/// <summary>
/// The uniform classes of a publish failure caused by the platform or the network, in <see cref="PublishResult.ErrorKind"/>.
/// The mapping from HTTP status to class and to <see cref="PublishResult.Retryable"/> is documented once in the Social guide.
/// </summary>
public static class PublishErrorKinds
{
    /// <summary>HTTP 429. Retryable after <see cref="PublishResult.RetryAfter"/> when the platform sent one.</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>HTTP 401: the credential is missing, expired or revoked. Not retryable until the host refreshes it.</summary>
    public const string Unauthorized = "unauthorized";

    /// <summary>HTTP 403: the credential may not do this. Not retryable.</summary>
    public const string Forbidden = "forbidden";

    /// <summary>Any other 4xx: the platform rejected the request. Not retryable.</summary>
    public const string InvalidRequest = "invalid_request";

    /// <summary>HTTP 5xx or 408. Retryable only where a repeat of the same publish cannot create a duplicate.</summary>
    public const string ServerError = "server_error";

    /// <summary>The request never left (name resolution, connection or TLS failure). The post was not created.</summary>
    public const string TransportError = "transport_error";

    /// <summary>The request may have reached the platform and the post may exist. Never retryable; reconcile first.</summary>
    public const string OutcomeUnknown = "outcome_unknown";
}
