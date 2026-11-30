namespace Lari.AI.Channels.WhatsApp.Contracts;

/// <summary>
/// One persisted raw webhook payload (mirrors the <c>whatsapp_webhook_inbox</c>
/// row). Byte-identical Meta retries share a payload hash and are stored once.
/// </summary>
public sealed record StoredWebhook(
    string PayloadHash,
    string Signature,
    byte[] Payload,
    DateTimeOffset ReceivedAt);
