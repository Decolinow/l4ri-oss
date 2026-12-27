namespace Lari.AI.Core.ChannelSettings;

/// <summary>The stored state of one channel conversation (tenant, channel, business account and sender).</summary>
public sealed record ChannelConversationRecord
{
    /// <summary>Conversation id.</summary>
    public required Guid Id { get; init; }

    /// <summary>Owning tenant.</summary>
    public required string TenantId { get; init; }

    /// <summary>Channel name.</summary>
    public required string Channel { get; init; }

    /// <summary>Business account (for WhatsApp, the phone number id).</summary>
    public required string ChannelAccountId { get; init; }

    /// <summary>The sender on the channel.</summary>
    public required string ExternalConversationId { get; init; }

    /// <summary>Agent session of the current service window.</summary>
    public required Guid AgentSessionId { get; init; }

    /// <summary>Latest message of the customer.</summary>
    public required DateTimeOffset LastCustomerMessageAt { get; init; }

    /// <summary>End of the 24-hour service window.</summary>
    public required DateTimeOffset ServiceWindowExpiresAt { get; init; }
}

/// <summary>Keeps channel conversations across restarts. Writes are compare-and-swap.</summary>
public interface IChannelConversationStore
{
    /// <summary>The conversation of the key, or null.</summary>
    ValueTask<ChannelConversationRecord?> GetAsync(
        string tenantId, string channel, string channelAccountId, string externalConversationId, CancellationToken cancellationToken = default);

    /// <summary>Adds the conversation; false when its key already has one.</summary>
    ValueTask<bool> TryAddAsync(ChannelConversationRecord conversation, CancellationToken cancellationToken = default);

    /// <summary>Replaces <paramref name="expected"/> with <paramref name="next"/>; false when it changed in between.</summary>
    ValueTask<bool> TryReplaceAsync(
        ChannelConversationRecord expected, ChannelConversationRecord next, CancellationToken cancellationToken = default);
}
