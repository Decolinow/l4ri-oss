namespace Lari.AI.Social.Domain;

/// <summary>
/// Content to publish to a public social network account, identified by <see cref="Network"/> (a lower-case network
/// id such as <c>facebook</c> or <c>tiktok</c>). It is deliberately distinct from <c>OutboundChannelMessage</c> in
/// <c>Lari.AI.Channels</c>: a publish has media + a caption + an optional scheduled time and no single recipient,
/// where a message has a recipient/conversation and a body. A platform that offers both is served by two adapters in
/// two packages: one implements <c>IChannelOutboundAdapter</c> (<c>Lari.AI.Channels</c>) and one implements
/// <see cref="Ports.IContentPublishingAdapter"/> (<c>Lari.AI.Social</c>). Neither package references the other.
/// </summary>
public sealed record PublishableContent(
    string Network,
    string Caption,
    IReadOnlyList<string> MediaStorageKeys,
    DateTimeOffset? ScheduledFor = null,
    IReadOnlyDictionary<string, string>? PlatformMetadata = null,
    string? IdempotencyKey = null,
    string? TenantId = null);
