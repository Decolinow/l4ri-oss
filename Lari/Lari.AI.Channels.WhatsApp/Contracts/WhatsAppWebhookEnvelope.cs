using System.Text.Json;

namespace Lari.AI.Channels.WhatsApp.Contracts;

/// <summary>
/// Resilient envelope for a WhatsApp Cloud API webhook payload. Only the
/// outer shape is strongly typed; the <c>value</c> content stays a
/// <see cref="JsonElement"/> so each message type is dispatched to its own
/// normalizer and the raw payload is preserved for audit.
/// </summary>
public sealed record WhatsAppWebhookEnvelope(
    string? Object,
    IReadOnlyList<WhatsAppWebhookEntry>? Entry);

/// <summary>One <c>entry</c> of the webhook envelope, normally one WhatsApp Business Account.</summary>
/// <param name="Id">The WhatsApp Business Account id.</param>
/// <param name="Changes">The changes carried by this entry.</param>
public sealed record WhatsAppWebhookEntry(
    string? Id,
    IReadOnlyList<WhatsAppWebhookChange>? Changes);

/// <summary>One <c>change</c> of an entry.</summary>
/// <param name="Field">The subscribed field that changed (for example <c>messages</c>).</param>
/// <param name="Value">The raw <c>value</c> object, left untyped so every message kind can be normalized separately.</param>
public sealed record WhatsAppWebhookChange(
    string? Field,
    JsonElement Value);
