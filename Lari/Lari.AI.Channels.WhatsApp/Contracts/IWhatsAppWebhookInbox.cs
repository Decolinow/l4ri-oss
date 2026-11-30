namespace Lari.AI.Channels.WhatsApp.Contracts;

/// <summary>
/// Durable inbox for raw webhook payloads. The webhook returns <c>200</c>
/// only after <see cref="StoreAsync"/> completes; byte-identical duplicate
/// payloads (Meta retries) are deduplicated — either ignored or persisted
/// idempotently — so the endpoint stays a safe idempotent ack.
/// </summary>
public interface IWhatsAppWebhookInbox
{
    /// <summary>Persists one raw webhook payload; a byte-identical payload is not stored twice.</summary>
    /// <param name="rawBody">The raw request body, exactly as received.</param>
    /// <param name="signature">The <c>X-Hub-Signature-256</c> header value that was validated.</param>
    /// <param name="receivedAt">Time the request was received.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    Task StoreAsync(
        ReadOnlyMemory<byte> rawBody,
        string signature,
        DateTimeOffset receivedAt,
        CancellationToken cancellationToken);
}
