namespace Lari.AI.Channels.Domain;

/// <summary>
/// Result of a single <see cref="Lari.AI.Channels.Ports.IChannelOutboundSender.SendAsync"/>
/// attempt. <see cref="Retryable"/> is <c>true</c> only when the sender has
/// classified the failure as transient and the provider is known not to have
/// accepted the message (for example HTTP 429 or 5xx). Any other failure is
/// terminal for the outbox entry, so the dispatcher does not re-send it.
/// </summary>
public sealed record OutboundSendResult(
    bool IsSuccess,
    string? ExternalMessageId = null,
    string? ErrorCode = null,
    string? ErrorDescription = null,
    bool Retryable = false)
{
    /// <summary>Creates a successful result carrying the provider-assigned message id.</summary>
    /// <param name="externalMessageId">The id the provider assigned to the accepted message.</param>
    public static OutboundSendResult Success(string externalMessageId)
        => new(true, externalMessageId);

    /// <summary>Creates a failed result with no external message id.</summary>
    /// <param name="errorCode">Provider or adapter error code (for example the HTTP status), if known.</param>
    /// <param name="errorDescription">Human-readable error text.</param>
    /// <param name="retryable"><c>true</c> only for transient failures where the provider did not accept the message; see <see cref="OutboundSendResult"/>.</param>
    public static OutboundSendResult Failure(string? errorCode, string errorDescription, bool retryable = false)
        => new(false, null, errorCode, errorDescription, retryable);
}
