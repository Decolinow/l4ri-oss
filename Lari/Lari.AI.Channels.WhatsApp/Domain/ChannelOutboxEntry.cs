using Lari.AI.Channels.Domain;

namespace Lari.AI.Channels.WhatsApp.Domain;

/// <summary>
/// One queued outbound message and its delivery lifecycle.
/// Mirrors the <c>channel_message_outbox</c> row; the 24-hour service window
/// is snapshotted at enqueue time so the delivery policy is deterministic
/// without a conversation store lookup.
/// </summary>
public sealed record ChannelOutboxEntry(
    Guid Id,
    string TenantId,
    Guid ConversationId,
    string Channel,
    string ChannelAccountId,
    string RecipientId,
    string? ReplyToExternalMessageId,
    OutboundChannelMessage Message,
    DateTimeOffset WindowExpiresAt,
    OutboxEntryStatus Status,
    string? ProviderMessageId,
    int Attempts,
    DateTimeOffset CreatedAt,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? SentAt,
    string? LastError,
    string? HoldReason = null);
