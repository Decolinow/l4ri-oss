using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Infrastructure.Blob;
using Lari.AI.Core.Status.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>Reports how long the blob-backed channel stores keep message text.</summary>
public sealed class WhatsAppOutboxRetentionSource : IRetentionSettingSource
{
    /// <inheritdoc/>
    public IEnumerable<RetentionSetting> RetentionSettings =>
    [
        new("whatsapp-outbox", "WhatsApp conversation text", WhatsAppOutboxRetentionService.Retention, "Fixed by the WhatsApp channel")
    ];
}

/// <summary>
/// Removes message text older than <see cref="Retention"/> from the blob-backed outbox and webhook inbox, whatever the state of the
/// entry. The in-memory stores are not swept, as they end with the process. Runs once at start-up and then hourly.
/// </summary>
public sealed class WhatsAppOutboxRetentionService(
    IChannelOutboxStore outbox,
    ILogger<WhatsAppOutboxRetentionService> logger,
    TimeProvider? clock = null,
    IWhatsAppInboxStore? inbox = null) : BackgroundService
{
    /// <summary>How long conversation text is kept (180 days, measured from creation).</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(180);
    /// <summary>Time between sweeps (one hour).</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Sweeps once, then every <see cref="Interval"/>; returns at once when the outbox is not blob-backed. A failed sweep is logged and retried on the next tick.</summary>
    /// <param name="stoppingToken">Signalled when the host is shutting down.</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (outbox is not BlobChannelOutboxStore)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, _clock);
        do
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "The WhatsApp retention sweep failed; it will retry on the next interval.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Removes what is older than the retention from every store that can, and returns how many items.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var cutoff = _clock.GetUtcNow() - Retention;
        var purged = 0;
        foreach (var store in new object?[] { outbox, inbox }.OfType<IWhatsAppContentStore>())
        {
            purged += await store.PurgeOlderThanAsync(cutoff, cancellationToken);
        }

        if (purged > 0)
        {
            logger.LogInformation("Purged {Count} WhatsApp entries older than {Retention}.", purged, Retention);
        }

        return purged;
    }
}
