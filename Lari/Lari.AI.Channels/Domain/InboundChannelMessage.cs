using System.Text.Json;

namespace Lari.AI.Channels.Domain;

/// <summary>
/// A normalized inbound user message produced by a channel adapter's
/// <see cref="Lari.AI.Channels.Ports.IChannelInboundNormalizer"/>.
/// <see cref="TenantId"/> is never taken from the wire — adapters resolve it
/// internally from transport-scoped identity (e.g. WhatsApp
/// <c>phone_number_id</c>).
/// </summary>
public sealed record InboundChannelMessage(
    string TenantId,
    string Channel,
    string ChannelAccountId,
    string ExternalConversationId,
    string ExternalMessageId,
    string SenderId,
    string? SenderName,
    ChannelMessageType Type,
    string? Text,
    DateTimeOffset OccurredAt,
    string? ReplyToExternalMessageId,
    IReadOnlyCollection<ChannelAttachment> Attachments,
    JsonDocument Metadata);
