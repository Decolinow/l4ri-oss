using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Contracts;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>
/// Applies outbound delivery-status updates (sent/delivered/read/failed)
/// received through the webhook to the outbox, preserving monotonic
/// transitions.
/// </summary>
public sealed class WhatsAppStatusProcessor(IChannelOutboxStore outbox, WhatsAppSpendGuard? spendGuard = null)
{
    private readonly IChannelOutboxStore _outbox = outbox;

    /// <summary>Applies each update to the outbox in order; updates with no matching outbox entry are ignored by the store.</summary>
    /// <param name="updates">The normalized delivery-status updates.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    public async Task ProcessAsync(
        IReadOnlyCollection<ChannelStatusUpdate> updates,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(updates);

        foreach (var update in updates)
        {
            await _outbox.ApplyStatusUpdateAsync(update, cancellationToken);
            if (spendGuard is not null)
            {
                await spendGuard.SettleAsync(update.ExternalMessageId, update.Status, update.PricingCategory, cancellationToken);
            }
        }
    }
}
