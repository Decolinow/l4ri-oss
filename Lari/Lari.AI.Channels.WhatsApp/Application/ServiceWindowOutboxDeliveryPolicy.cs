using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Ports;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>
/// Delivers an outbox entry only while the conversation's 24-hour service
/// window is open (<c>WindowExpiresAt &gt; now</c>), matching the window rule
/// in the WhatsApp service-window rules. Approved template messages are the
/// exception: Meta allows them outside the window, so an entry carrying a
/// <c>TemplateName</c> is delivered regardless ("Template obrigatório").
/// </summary>
public sealed class ServiceWindowOutboxDeliveryPolicy : IChannelOutboxDeliveryPolicy
{
    /// <inheritdoc/>
    public ChannelOutboxDeliveryDecision Decide(
        ChannelOutboxEntry entry,
        DateTimeOffset now)
        => entry.WindowExpiresAt > now
            || !string.IsNullOrWhiteSpace(entry.Message.TemplateName)
                ? ChannelOutboxDeliveryDecision.Deliver
                : ChannelOutboxDeliveryDecision.Hold;
}
