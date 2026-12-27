using System.Collections.Concurrent;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.WhatsApp.Configuration;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// In-memory <see cref="IChannelConversationResolver"/> for the MVP host:
/// maps a <c>phone_number_id</c> (channel account id) to the configured
/// tenant, and creates/reuses a <see cref="ChannelConversation"/> keyed by
/// tenant + channel + account + sender. Each customer message reopens the
/// 24-hour service window from its own timestamp.
/// </summary>
public sealed class InMemoryChannelConversationResolver(
    IOptions<WhatsAppOptions> options,
    WhatsAppTenantSettingsService? settings = null) : IChannelConversationResolver
{
    private readonly WhatsAppOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, ChannelConversation> _conversations =
        new(StringComparer.Ordinal);

    /// <summary>Snapshot of all conversations created so far, for tests and observability.</summary>
    public IReadOnlyCollection<ChannelConversation> All => _conversations.Values.ToArray();

    /// <inheritdoc/>
    /// <remarks>
    /// A message without a tenant id uses <c>WhatsAppOptions.TenantId</c>. A message arriving after the stored service window expired rotates the agent session id.
    /// Conversations are kept for the process lifetime and are thread-safe through a <see cref="System.Collections.Concurrent.ConcurrentDictionary{TKey,TValue}"/>.
    /// </remarks>
    public async Task<ChannelConversation> ResolveAsync(
        InboundChannelMessage message,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(message);

        var tenantId = !string.IsNullOrWhiteSpace(message.TenantId)
            ? message.TenantId
            : settings is null
                ? _options.TenantId
                : await settings.ResolveTenantAsync(message.ChannelAccountId, cancellationToken);

        var key = BuildKey(tenantId, message.ChannelAccountId, message.ExternalConversationId);
        var occurredAt = message.OccurredAt;

        var conversation = _conversations.AddOrUpdate(
            key,
            _ => new ChannelConversation(
                Guid.CreateVersion7(),
                tenantId,
                message.Channel,
                message.ChannelAccountId,
                message.ExternalConversationId,
                AgentSessionId: Guid.CreateVersion7(),
                ChannelConversationMode.Bot,
                LastCustomerMessageAt: occurredAt,
                CustomerServiceWindowExpiresAt: occurredAt.AddHours(24)),
            (_, existing) => existing.CustomerServiceWindowExpiresAt <= occurredAt
                // A message arriving after the previous 24-hour window closed
                // starts a new service window, which also rotates the
                // agent session so the agent context does not accumulate
                // across days.
                ? existing with
                {
                    LastCustomerMessageAt = occurredAt,
                    CustomerServiceWindowExpiresAt = occurredAt.AddHours(24),
                    AgentSessionId = Guid.CreateVersion7(),
                }
                : existing with
                {
                    LastCustomerMessageAt = occurredAt,
                    CustomerServiceWindowExpiresAt = occurredAt.AddHours(24),
                });

        return conversation;
    }

    private static string BuildKey(
        string tenantId,
        string channelAccountId,
        string externalConversationId)
        => $"{tenantId}|{channelAccountId}|{externalConversationId}";
}
