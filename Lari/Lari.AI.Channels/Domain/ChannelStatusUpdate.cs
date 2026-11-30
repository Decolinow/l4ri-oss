namespace Lari.AI.Channels.Domain;

/// <summary>
/// Delivery status update for an outbound message received from the
/// transport (WhatsApp status webhook). States are monotonic.
/// </summary>
public sealed record ChannelStatusUpdate(
    string ExternalMessageId,
    ChannelMessageStatus Status,
    DateTimeOffset OccurredAt,
    string? ErrorDescription = null);
