using Lari.AI.Channels.Domain;
using Lari.AI.Channels.Ports;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Core.ChannelSettings;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// <see cref="IChannelConversationResolver"/> over an <see cref="IChannelConversationStore"/>: conversations survive restarts and
/// replicas, and the tenant comes from the business number's saved configuration.
/// </summary>
public sealed class DurableChannelConversationResolver(
    IChannelConversationStore store,
    WhatsAppTenantSettingsService settings) : IChannelConversationResolver
{
    private const int MaxAttempts = 5;
    private static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <inheritdoc/>
    public async Task<ChannelConversation> ResolveAsync(InboundChannelMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var tenantId = string.IsNullOrWhiteSpace(message.TenantId)
            ? await settings.ResolveTenantAsync(message.ChannelAccountId, cancellationToken)
            : message.TenantId;
        var at = message.OccurredAt;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var existing = await store.GetAsync(
                tenantId, message.Channel, message.ChannelAccountId, message.ExternalConversationId, cancellationToken);
            if (existing is null)
            {
                var created = new ChannelConversationRecord
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    Channel = message.Channel,
                    ChannelAccountId = message.ChannelAccountId,
                    ExternalConversationId = message.ExternalConversationId,
                    AgentSessionId = Guid.CreateVersion7(),
                    LastCustomerMessageAt = at,
                    ServiceWindowExpiresAt = at + Window
                };
                if (await store.TryAddAsync(created, cancellationToken))
                {
                    return ToConversation(created);
                }

                continue;
            }

            // A late, older message never shortens the window.
            var last = at > existing.LastCustomerMessageAt ? at : existing.LastCustomerMessageAt;
            var next = existing with
            {
                LastCustomerMessageAt = last,
                ServiceWindowExpiresAt = last + Window,
                AgentSessionId = existing.ServiceWindowExpiresAt <= at ? Guid.CreateVersion7() : existing.AgentSessionId
            };
            if (next == existing || await store.TryReplaceAsync(existing, next, cancellationToken))
            {
                return ToConversation(next);
            }
        }

        throw new InvalidOperationException("The channel conversation kept changing while it was being resolved.");
    }

    private static ChannelConversation ToConversation(ChannelConversationRecord record)
        => new(
            record.Id, record.TenantId, record.Channel, record.ChannelAccountId, record.ExternalConversationId,
            record.AgentSessionId, ChannelConversationMode.Bot, record.LastCustomerMessageAt, record.ServiceWindowExpiresAt);
}
