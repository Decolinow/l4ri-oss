namespace Lari.AI.Channels.Domain;

/// <summary>
/// Delivery lifecycle states of an outbound channel message, mirroring the
/// states transports expose (WhatsApp: sent / delivered / read / failed).
/// Transitions are monotonic — a later state never downgrades an earlier one.
/// </summary>
public enum ChannelMessageStatus
{
    /// <summary>The transport has sent the message towards the recipient.</summary>
    Sent,
    /// <summary>The message reached the recipient's device.</summary>
    Delivered,
    /// <summary>The recipient has read the message.</summary>
    Read,
    /// <summary>The transport reported that delivery failed.</summary>
    Failed,
    /// <summary>The recipient played a voice message.</summary>
    Played,
}
