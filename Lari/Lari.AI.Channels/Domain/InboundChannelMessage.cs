using System.Text.Json;
using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Channels.Domain;

/// <summary>
/// A normalized inbound user message produced by a channel adapter's
/// <see cref="Lari.AI.Channels.Ports.IChannelInboundNormalizer"/>.
/// <see cref="TenantId"/> is never taken from the wire — adapters resolve it
/// internally from transport-scoped identity (e.g. WhatsApp
/// <c>phone_number_id</c>).
/// </summary>
/// <remarks>
/// <see cref="ReplyId"/> is the machine-readable id of the button or list row the sender tapped; <see cref="Text"/> then carries its label.
/// <see cref="SenderUserId"/> is the transport's business-scoped user id (WhatsApp BSUID), when sent. A transport may omit the phone number,
/// in which case <see cref="SenderId"/> and <see cref="ExternalConversationId"/> are that user id.
/// </remarks>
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
    JsonDocument Metadata,
    string? ReplyId = null,
    string? SenderUserId = null)
{
    /// <summary>How <see cref="Text"/> arrived. An adapter that transcribes audio sets it.</summary>
    public InputOrigin InputOrigin { get; init; } = InputOrigin.Typed;

    /// <summary>Whether the message was spoken: an audio message counts whatever its origin says.</summary>
    public bool IsFromVoice => Type == ChannelMessageType.Audio || InputOrigin.IsVoice();
}
