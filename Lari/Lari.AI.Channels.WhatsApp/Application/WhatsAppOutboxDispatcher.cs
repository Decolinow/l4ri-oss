using Lari.AI.Channels.Ports;
using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Configuration;
using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Ports;
using Lari.AI.Core.Identity.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>
/// Delivery worker for the outbox: reads due entries,
/// applies the 24-hour window policy, hands each to the
/// <see cref="IChannelOutboundSender"/> (never calling the Graph API from the
/// agent runtime), and records acceptance or schedules a retry.
/// </summary>
public sealed class WhatsAppOutboxDispatcher(
    IChannelOutboxStore store,
    IChannelOutboundSender sender,
    IChannelOutboxDeliveryPolicy deliveryPolicy,
    IOptions<WhatsAppOptions> options,
    TimeProvider clock,
    IEnumerable<IChannelActivityObserver>? activityObservers = null,
    ITenantStore? tenants = null,
    WhatsAppSpendGuard? spendGuard = null)
{
    private const string InactiveTenantReason = "organização inativa";

    private readonly IChannelOutboxStore _store = store;
    private readonly IChannelOutboundSender _sender = sender;
    private readonly IChannelOutboxDeliveryPolicy _deliveryPolicy = deliveryPolicy;
    private readonly WhatsAppOptions _options = options.Value;
    private readonly TimeProvider _clock = clock;
    private readonly IReadOnlyList<IChannelActivityObserver> _activityObservers =
        activityObservers?.ToArray() ?? [];

    /// <summary>Dispatches one batch of due outbox entries; returns the batch size.</summary>
    public async Task<int> DispatchDueAsync(int maxBatchSize, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var due = await _store.GetPendingAsync(maxBatchSize, now, cancellationToken);

        foreach (var entry in due)
        {
            var holdReason =
                await TenantGate.IsInactiveAsync(tenants, entry.TenantId, cancellationToken) ? InactiveTenantReason
                : _deliveryPolicy.Decide(entry, now) == ChannelOutboxDeliveryDecision.Hold ? WhatsAppSpendGuard.WindowReason
                : spendGuard is null ? null
                : await spendGuard.TryReserveAsync(entry, now, cancellationToken);
            if (holdReason is not null)
            {
                await _store.HoldAsync(
                    entry.Id,
                    now + _options.HoldRetryDelay,
                    holdReason,
                    cancellationToken);
                continue;
            }

            await _store.MarkSendingAsync(entry.Id, cancellationToken);

            // a transport exception must never leave the entry stranded in
            // Sending. The claim is rolled back to a failed state with retry
            // backoff so the next dispatch re-attempts it instead of waiting
            // for a host restart.
            try
            {
                var result = await _sender.SendAsync(
                    spendGuard is null ? entry.Message : entry.Message with { SpendReserved = true }, cancellationToken);

                if (result.IsSuccess)
                {
                    await _store.MarkAcceptedAsync(
                        entry.Id,
                        result.ExternalMessageId ?? string.Empty,
                        now,
                        cancellationToken);
                    if (spendGuard is not null)
                    {
                        await spendGuard.AcceptedAsync(entry.Id, result.ExternalMessageId);
                    }

                    var providerMessageId = string.IsNullOrWhiteSpace(result.ExternalMessageId)
                        ? entry.Id.ToString("N")
                        : result.ExternalMessageId;
                    var observation = new ChannelActivityObservation(
                        entry.TenantId,
                        entry.Channel,
                        entry.ChannelAccountId,
                        entry.RecipientId,
                        providerMessageId,
                        entry.RecipientId,
                        null,
                        entry.Message.Text,
                        now,
                        IsInbound: false,
                        entry.ReplyToExternalMessageId);
                    foreach (var observer in _activityObservers)
                    {
                        try
                        {
                            await observer.ObserveAsync(observation, cancellationToken);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                            // Delivery is already accepted. An observer must
                            // not turn a successful transport call into a
                            // retry; a downstream projection is idempotent and can
                            // be replayed from the accepted outbox entry.
                        }
                    }
                }
                else if (result.Retryable)
                {
                    if (spendGuard is not null)
                    {
                        await spendGuard.ReleaseAsync(entry.Id);
                    }

                    // Transient and classified by the sender (for example HTTP 429 or 5xx):
                    // the provider did not accept the message, so reschedule with backoff.
                    await _store.MarkSendFailedAsync(
                        entry.Id,
                        result.ErrorCode,
                        result.ErrorDescription ?? "Unknown send error.",
                        now,
                        _options.MaxOutboxAttempts,
                        cancellationToken);
                }
                else
                {
                    // Terminal rejection: re-sending would not change the outcome.
                    if (spendGuard is not null)
                    {
                        await spendGuard.ReleaseAsync(entry.Id);
                    }

                    await _store.MarkDeadLetterAsync(
                        entry.Id,
                        result.ErrorCode,
                        result.ErrorDescription ?? "Unknown send error.",
                        cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // An unclassified exception is ambiguous: the request may have reached
                // the provider and been accepted before the failure surfaced. Re-sending
                // could publish the message twice, so the entry is dead-lettered for
                // review instead of being retried. The claim is still never stranded in Sending.
                await _store.MarkDeadLetterAsync(
                    entry.Id,
                    null,
                    ex.Message,
                    cancellationToken);
            }
        }

        return due.Count;
    }
}
