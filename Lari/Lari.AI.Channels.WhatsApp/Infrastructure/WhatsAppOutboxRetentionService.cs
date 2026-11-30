using Lari.AI.Channels.WhatsApp.Contracts;
using Lari.AI.Channels.WhatsApp.Infrastructure.Blob;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Channels.WhatsApp.Infrastructure;

/// <summary>
/// Removes outbox entries that were read long ago. Only the blob-backed outbox keeps entries as
/// blobs, so the sweep does nothing for other stores. Runs once at start-up and then hourly.
/// </summary>
public sealed class WhatsAppOutboxRetentionService(
    IChannelOutboxStore outbox,
    ILogger<WhatsAppOutboxRetentionService> logger,
    TimeProvider? clock = null) : BackgroundService
{
    /// <summary>Age beyond which a read outbox entry is purged (30 days, measured from creation).</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    /// <summary>Time between sweeps (one hour).</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Sweeps once, then every <see cref="Interval"/>, purging read entries older than <see cref="Retention"/>; returns at once when the outbox is not blob-backed. A failed sweep is logged and retried on the next tick.</summary>
    /// <param name="stoppingToken">Signalled when the host is shutting down.</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (outbox is not BlobChannelOutboxStore blobOutbox)
        {
            return;
        }

        using var timer = new PeriodicTimer(Interval, _clock);
        do
        {
            try
            {
                var purged = await blobOutbox.PurgeReadEntriesAsync(_clock.GetUtcNow() - Retention, stoppingToken);
                if (purged > 0)
                {
                    logger.LogInformation("Purged {Count} read WhatsApp outbox entries older than {Retention}.", purged, Retention);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "The WhatsApp outbox retention sweep failed; it will retry on the next interval.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
