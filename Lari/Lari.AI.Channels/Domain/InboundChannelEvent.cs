namespace Lari.AI.Channels.Domain;

/// <summary>
/// One normalized event extracted from a raw webhook payload: either an
/// inbound user message or an outbound delivery-status update.
/// </summary>
public sealed record InboundChannelEvent(
    string Channel,
    string ChannelAccountId,
    DateTimeOffset OccurredAt,
    InboundChannelMessage? Message = null,
    ChannelStatusUpdate? StatusUpdate = null)
{
    /// <summary><c>true</c> when <see cref="Message"/> is set (an inbound user message).</summary>
    public bool IsMessage => Message is not null;

    /// <summary><c>true</c> when <see cref="StatusUpdate"/> is set (an outbound delivery-status update).</summary>
    public bool IsStatusUpdate => StatusUpdate is not null;
}
