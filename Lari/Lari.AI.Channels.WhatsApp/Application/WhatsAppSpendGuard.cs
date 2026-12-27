using Lari.AI.Channels.Domain;
using Lari.AI.Channels.WhatsApp.Domain;
using Lari.AI.Channels.WhatsApp.Infrastructure;
using Lari.AI.Core.ChannelSettings;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Channels.WhatsApp.Application;

/// <summary>Spend limits of one tenant.</summary>
public sealed record WhatsAppSpendSettings
{
    /// <summary>Monthly ceiling, in the currency of <see cref="Prices"/>.</summary>
    public decimal MonthlyCap { get; init; } = 50m;
    /// <summary>Share of the ceiling that raises the warning.</summary>
    public decimal WarningRatio { get; init; } = 0.8m;
    /// <summary>Free service messages per business number per month.</summary>
    public int FreeServiceMessages { get; init; } = 1000;
    /// <summary>Price per category.</summary>
    public ChannelPriceTable Prices { get; init; } = ChannelPriceTable.EstimatedBrl;
    /// <summary>True for the simulator; simulated spend is metered apart from real spend.</summary>
    public bool Simulated { get; init; }
}

/// <summary>Where the guard reads a tenant's limits; without one the defaults apply.</summary>
public interface IWhatsAppSpendSettingsSource
{
    /// <summary>The limits in force for the tenant.</summary>
    ValueTask<WhatsAppSpendSettings> GetAsync(string tenantId, CancellationToken cancellationToken);
}

/// <summary>The month's spend of one tenant.</summary>
/// <param name="Committed">Delivered messages plus messages sent and not yet confirmed.</param>
/// <param name="Spent">Delivered messages only.</param>
/// <param name="Cap">The monthly ceiling.</param>
/// <param name="Currency">Currency of the amounts.</param>
/// <param name="FreeServiceUsed">Service messages counted against the free allowance, all numbers.</param>
public sealed record WhatsAppSpendSnapshot(
    decimal Committed, decimal Spent, decimal Cap, string Currency, int FreeServiceUsed);

/// <summary>Told once per tenant and month when spend reaches the warning share of the ceiling.</summary>
public interface IWhatsAppSpendAlert
{
    /// <summary>Raises the warning.</summary>
    Task WarnAsync(string tenantId, WhatsAppSpendSnapshot spend, CancellationToken cancellationToken);
}

/// <summary>
/// Meters WhatsApp messages and holds those that may not be paid for: any paid message outside the 24-hour
/// window (the reply waits until the person writes), and any paid message past the monthly ceiling.
/// The amount is reserved before the send, so a queue cannot pass the ceiling while delivery reports are pending.
/// The meter lives in <see cref="IWhatsAppSpendStore"/>, which checks the ceiling and writes the reservation as one
/// operation, so replicas sharing the store cannot pass it together.
/// </summary>
public sealed class WhatsAppSpendGuard(
    TimeProvider clock,
    IWhatsAppSpendSettingsSource? settingsSource = null,
    IEnumerable<IWhatsAppSpendAlert>? alerts = null,
    ILogger<WhatsAppSpendGuard>? logger = null,
    IWhatsAppSpendStore? store = null)
{
    /// <summary>Hold reason at the monthly ceiling.</summary>
    public const string CapReason = "teto do WhatsApp";
    /// <summary>Hold reason for a paid message outside the service window.</summary>
    public const string WindowReason = "fora da janela de 24 h: espera a pessoa escrever";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IWhatsAppSpendStore _store = store ?? new InMemoryWhatsAppSpendStore();
    private readonly IReadOnlyList<IWhatsAppSpendAlert> _alerts = alerts?.ToArray() ?? [];

    /// <summary>
    /// Reserves the cost of sending <paramref name="entry"/>. Returns <c>null</c> when it may be sent, or the reason
    /// it must be held.
    /// </summary>
    public async Task<string?> TryReserveAsync(
        ChannelOutboxEntry entry, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var settings = await SettingsAsync(entry.TenantId, cancellationToken);
        var month = Month(now);
        var category = string.IsNullOrWhiteSpace(entry.Message.TemplateName)
            ? ChannelPricingCategories.Service
            : ChannelPricingCategories.Utility;
        WhatsAppSpendSnapshot? warning = null;

        // A retry of the same entry replaces its earlier reservation.
        var reservation = await _store.ReserveAsync(
            new WhatsAppSpendRequest
            {
                Charge = new WhatsAppSpendCharge
                {
                    EntryId = entry.Id,
                    TenantId = entry.TenantId,
                    Month = month,
                    Simulated = settings.Simulated,
                    Account = entry.ChannelAccountId,
                    Category = category,
                    Cost = settings.Prices.PriceOf(category),
                },
                MonthlyCap = settings.MonthlyCap,
                FreeAllowance = category == ChannelPricingCategories.Service ? settings.FreeServiceMessages : 0,
                PaidAllowed = entry.WindowExpiresAt > now,
            },
            cancellationToken);

        if (reservation.Charge is not { } charge)
        {
            return Held(entry, reservation.Hold == WhatsAppSpendHold.Cap ? CapReason : WindowReason);
        }

        if (charge.Cost > 0
            && reservation.Charges.Sum(c => c.Cost) >= settings.MonthlyCap * settings.WarningRatio
            && await _store.TryMarkWarnedAsync(entry.TenantId, month, settings.Simulated, cancellationToken))
        {
            warning = Snapshot(reservation.Charges, settings);
        }

        if (warning is not null)
        {
            logger?.LogWarning(
                "WhatsApp spend of tenant {TenantId} reached {Committed} of {Cap} {Currency}.",
                entry.TenantId, warning.Committed, warning.Cap, warning.Currency);
            foreach (var alert in _alerts)
            {
                try
                {
                    await alert.WarnAsync(entry.TenantId, warning, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogError(ex, "WhatsApp spend warning could not be delivered.");
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Reserves the cost of a message sent without an outbox entry, under <paramref name="id"/>. A template is taken
    /// as outside the service window, so it is held when it would be paid; any other message can only be delivered
    /// inside the window.
    /// </summary>
    public Task<string?> TryReserveDirectAsync(
        Guid id, string tenantId, OutboundChannelMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var now = clock.GetUtcNow();
        return TryReserveAsync(
            new ChannelOutboxEntry(
                id, tenantId, Guid.Empty, message.Channel, message.ChannelAccountId, message.ExternalConversationId,
                message.ReplyToExternalMessageId, message,
                string.IsNullOrWhiteSpace(message.TemplateName) ? now.AddHours(24) : now,
                OutboxEntryStatus.Pending, ProviderMessageId: null, Attempts: 0, now, NextAttemptAt: null, SentAt: null,
                LastError: null),
            now,
            cancellationToken);
    }

    /// <summary>
    /// Links the provider's message id to the reservation, so delivery reports find it. A store failure is logged, not
    /// thrown: the message was already accepted.
    /// </summary>
    public Task AcceptedAsync(Guid entryId, string? providerMessageId)
        => string.IsNullOrWhiteSpace(providerMessageId)
            ? Task.CompletedTask
            : AfterSendAsync(entryId, async () =>
            {
                if (await _store.GetAsync(entryId, CancellationToken.None) is { } charge)
                {
                    await _store.SaveAsync(charge with { ProviderMessageId = providerMessageId }, CancellationToken.None);
                }
            });

    /// <summary>Drops the reservation of a message the provider refused. A store failure is logged, not thrown.</summary>
    public Task ReleaseAsync(Guid entryId)
        => AfterSendAsync(entryId, () => _store.RemoveAsync(entryId, CancellationToken.None).AsTask());

    /// <summary>
    /// Applies a delivery report. <c>Delivered</c> and <c>Read</c> turn the reservation into spend, <c>Failed</c> drops
    /// it. <paramref name="pricingCategory"/> is the category the provider billed, when it reports one.
    /// </summary>
    public async Task SettleAsync(
        string externalMessageId,
        ChannelMessageStatus status,
        string? pricingCategory = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (await _store.FindByProviderMessageIdAsync(externalMessageId, cancellationToken) is not { } charge)
            {
                return;
            }

            if (status == ChannelMessageStatus.Failed)
            {
                if (!charge.Delivered)
                {
                    await _store.RemoveAsync(charge.EntryId, cancellationToken);
                }

                return;
            }

            var settled = charge;
            if (!string.IsNullOrWhiteSpace(pricingCategory)
                && !string.Equals(pricingCategory, charge.Category, StringComparison.OrdinalIgnoreCase))
            {
                var settings = await SettingsAsync(charge.TenantId, cancellationToken);
                var billed = pricingCategory.ToLowerInvariant();
                settled = settled with { Category = billed, Cost = settings.Prices.PriceOf(billed) };
            }

            if (status is ChannelMessageStatus.Delivered or ChannelMessageStatus.Read)
            {
                settled = settled with { Delivered = true };
            }

            if (settled != charge)
            {
                await _store.SaveAsync(settled, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The current month's spend of a tenant, for the spend screen.</summary>
    public async Task<WhatsAppSpendSnapshot> GetSpendAsync(string tenantId, CancellationToken cancellationToken)
    {
        var settings = await SettingsAsync(tenantId, cancellationToken);
        var charges = await _store.ListAsync(tenantId, Month(clock.GetUtcNow()), settings.Simulated, cancellationToken);
        return Snapshot(charges, settings);
    }

    private async Task AfterSendAsync(Guid entryId, Func<Task> write)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            await write();
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "WhatsApp spend of message {EntryId} could not be updated.", entryId);
        }
        finally
        {
            _gate.Release();
        }
    }

    private ValueTask<WhatsAppSpendSettings> SettingsAsync(string tenantId, CancellationToken cancellationToken)
        => settingsSource?.GetAsync(tenantId, cancellationToken) ?? ValueTask.FromResult(new WhatsAppSpendSettings());

    private static string Month(DateTimeOffset now)
        => now.UtcDateTime.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);

    private string Held(ChannelOutboxEntry entry, string reason)
    {
        // The held entry is offered again on every retry, so it is logged only when the reason changes.
        if (entry.HoldReason != reason)
        {
            logger?.LogInformation("WhatsApp message {EntryId} held: {Reason}.", entry.Id, reason);
        }

        return reason;
    }

    private static WhatsAppSpendSnapshot Snapshot(
        IReadOnlyList<WhatsAppSpendCharge> charges, WhatsAppSpendSettings settings)
        => new(
            charges.Sum(c => c.Cost),
            charges.Where(c => c.Delivered).Sum(c => c.Cost),
            settings.MonthlyCap,
            settings.Prices.Currency,
            charges.Count(c => c.Category == ChannelPricingCategories.Service));
}
