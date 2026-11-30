namespace Lari.AI.Channels.Domain;

/// <summary>
/// A channel conversation bound to a LARI agent session. Tracks the 24-hour
/// service window (WhatsApp) so outbound free-form messages are only sent
/// while the window is open.
/// </summary>
public sealed record ChannelConversation(
    Guid Id,
    string TenantId,
    string Channel,
    string ChannelAccountId,
    string ExternalConversationId,
    Guid? AgentSessionId,
    ChannelConversationMode Mode,
    DateTimeOffset? LastCustomerMessageAt = null,
    DateTimeOffset? CustomerServiceWindowExpiresAt = null)
{
    /// <summary>
    /// True when free-form responses are currently allowed: the conversation
    /// had a customer message and the 24-hour window has not expired.
    /// </summary>
    public bool IsServiceWindowOpen
        => CustomerServiceWindowExpiresAt is { } expiresAt
           && expiresAt > DateTimeOffset.UtcNow;
}
