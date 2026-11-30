namespace Lari.AI.Channels.WhatsApp.Domain;

/// <summary>Outcome of the 24-hour service window policy for one outbox entry.</summary>
public enum ChannelOutboxDeliveryDecision
{
    /// <summary>The entry may be sent now.</summary>
    Deliver,
    /// <summary>The entry must wait: the 24-hour service window is closed and it is not a template message.</summary>
    Hold,
}
