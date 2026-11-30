using Lari.AI.Channels.Domain;

namespace Lari.AI.Channels.WhatsApp.Domain;

/// <summary>
/// Payload used to enqueue a new outbox entry. <c>WindowExpiresAt</c>
/// snapshots the conversation's 24-hour service window so delivery can be
/// re-checked deterministically without resolving the conversation again.
/// </summary>
public sealed record ChannelOutboxEnvelope(
    string TenantId,
    Guid ConversationId,
    string Channel,
    string ChannelAccountId,
    string RecipientId,
    OutboundChannelMessage Message,
    DateTimeOffset WindowExpiresAt,
    string? ReplyToExternalMessageId = null);
