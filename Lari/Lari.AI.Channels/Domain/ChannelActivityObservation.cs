namespace Lari.AI.Channels.Domain;

/// <summary>
/// A channel-neutral observation emitted after transport normalization. A
/// consumer may project it into an application, analytics system or another bounded context
/// without making the channel package depend on that consumer.
/// </summary>
public sealed record ChannelActivityObservation(
    string TenantId,
    string Channel,
    string ChannelAccountId,
    string ExternalConversationId,
    string ExternalMessageId,
    string? PeerId,
    string? PeerName,
    string? Text,
    DateTimeOffset OccurredAt,
    bool IsInbound,
    string? ReplyToExternalMessageId = null);
