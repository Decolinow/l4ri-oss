using Lari.AI.Channels.WhatsApp.Domain;

namespace Lari.AI.Channels.WhatsApp.Ports;

/// <summary>
/// Decides whether an outbox entry may be delivered now. WhatsApp free-form
/// messages are only allowed inside the 24-hour service window; outside it the entry is held until the user reopens the window.
/// </summary>
public interface IChannelOutboxDeliveryPolicy
{
    /// <summary>Decides whether the entry may be delivered at <paramref name="now"/>.</summary>
    /// <param name="entry">The outbox entry.</param>
    /// <param name="now">The current time.</param>
    /// <returns><c>Deliver</c> or <c>Hold</c>.</returns>
    ChannelOutboxDeliveryDecision Decide(
        ChannelOutboxEntry entry,
        DateTimeOffset now);
}
