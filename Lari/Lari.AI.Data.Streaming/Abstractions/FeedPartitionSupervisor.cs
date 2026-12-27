using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Data.Streaming;

/// <summary>
/// Reads one partition of the run event feed (<see cref="IRunEventFeed"/>) for the replica it runs in. A partition has one active
/// reader at a time: the holder of the lease <c>run-event-feed:{partition}</c> (<see cref="IDistributedLockService"/>), renewed every
/// third of its lifetime. A replica that loses the lease stops reading; another replica acquires it and continues from the last
/// acknowledged entry. Every replica tries every partition it does not hold, so partitions spread over the replicas and fail over by
/// themselves. A delivery is acknowledged after the router handled it; one that failed is not acknowledged, so the feed delivers it
/// again after its claim idle time. Without a lock service the partition is read unguarded (a single replica).
/// </summary>
internal sealed class FeedPartitionSupervisor(
    IRunEventFeed feed,
    ILariEventRouter router,
    IDistributedLockService? locks,
    int partition,
    string consumer,
    ILogger? logger = null,
    TimeSpan? leaseLifetime = null,
    TimeSpan? retryDelay = null)
{
    private readonly TimeSpan _leaseLifetime = leaseLifetime ?? TimeSpan.FromSeconds(30);
    private readonly TimeSpan _retryDelay = retryDelay ?? TimeSpan.FromSeconds(3);

    /// <summary>The name of the lease of <paramref name="partition"/>.</summary>
    public static string LeaseName(int partition) => $"run-event-feed:{partition}";

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (locks is null)
                {
                    await ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var lease = await locks.AcquireLockAsync(LeaseName(partition), _leaseLifetime, cancellationToken).ConfigureAwait(false);
                    if (lease is not null)
                    {
                        await using (lease.ConfigureAwait(false))
                        {
                            await ReadHoldingAsync(lease, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger?.LogError(exception, "Reading partition {Partition} of the run event feed stopped; retrying in {RetryDelay}.", partition, _retryDelay);
            }

            try
            {
                // A replica that does not hold the lease looks again later; one that lost it or failed waits before retrying.
                await Task.Delay(_retryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task ReadHoldingAsync(IDistributedLockHandle lease, CancellationToken cancellationToken)
    {
        using var held = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var renewal = RenewAsync(lease, held);
        try
        {
            await ReadAsync(held.Token).ConfigureAwait(false);
        }
        finally
        {
            await held.CancelAsync().ConfigureAwait(false);
            await renewal.ConfigureAwait(false);
        }
    }

    // Renews the lease every third of its lifetime; a failed renewal (the lease was taken over, or Redis is gone) ends the reading.
    private async Task RenewAsync(IDistributedLockHandle lease, CancellationTokenSource held)
    {
        var interval = _leaseLifetime / 3;
        try
        {
            while (!held.IsCancellationRequested)
            {
                await Task.Delay(interval, held.Token).ConfigureAwait(false);
                if (!await lease.RenewAsync(held.Token).ConfigureAwait(false))
                {
                    logger?.LogWarning("Lost the lease of partition {Partition} of the run event feed; another replica reads it now.", partition);
                    await held.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The reading ended first.
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Renewing the lease of partition {Partition} of the run event feed failed; reading stops.", partition);
            await held.CancelAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The most deliveries routed together as one batch.</summary>
    internal const int MaxBatchSize = 100;

    // The feed is read by a producer task into a small channel, and the deliveries that are already waiting when the router is free are
    // routed together: one write to a batch sink instead of one per event. A single waiting delivery is routed on its own, with no delay.
    private async Task ReadAsync(CancellationToken cancellationToken)
    {
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var channel = System.Threading.Channels.Channel.CreateBounded<RunEventDelivery>(
            new System.Threading.Channels.BoundedChannelOptions(MaxBatchSize) { SingleReader = true, SingleWriter = true });
        var producer = Task.Run(async () =>
        {
            try
            {
                await foreach (var delivery in feed.ConsumePartitionAsync(partition, consumer, reading.Token).ConfigureAwait(false))
                {
                    await channel.Writer.WriteAsync(delivery, reading.Token).ConfigureAwait(false);
                }

                channel.Writer.TryComplete();
            }
            catch (Exception exception)
            {
                channel.Writer.TryComplete(exception);
            }
        }, CancellationToken.None);

        try
        {
            var batch = new List<RunEventDelivery>(MaxBatchSize);
            while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                batch.Clear();
                while (batch.Count < MaxBatchSize && channel.Reader.TryRead(out var delivery))
                {
                    batch.Add(delivery);
                }

                await RouteAsync(batch, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await reading.CancelAsync().ConfigureAwait(false);
            await producer.ConfigureAwait(false);
        }
    }

    private async Task RouteAsync(List<RunEventDelivery> batch, CancellationToken cancellationToken)
    {
        if (batch.Count > 1)
        {
            try
            {
                await router.RouteEventsAsync(batch.Select(delivery => delivery.Event).ToArray(), cancellationToken).ConfigureAwait(false);
                foreach (var delivery in batch)
                {
                    await delivery.AcknowledgeAsync().ConfigureAwait(false);
                }

                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // The batch is not acknowledged as a whole: each event is routed on its own, so that a failing one does not hold back
                // the others (a sink that keeps repeats apart by event id sees the repeats of the part that was written).
                logger?.LogWarning(
                    exception,
                    "Routing a batch of {Count} events of partition {Partition} failed; its events are routed one by one.",
                    batch.Count,
                    partition);
            }
        }

        foreach (var delivery in batch)
        {
            try
            {
                await router.RouteEventAsync(delivery.Event, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // One failing sink must not end routing for every later event; the delivery stays unacknowledged and
                // comes back after the claim idle time.
                logger?.LogError(
                    exception,
                    "Routing event {EventId} of run {RunId} failed; it is delivered again later and later events are still routed.",
                    delivery.Event.EventId,
                    delivery.Event.RunId);
                continue;
            }

            await delivery.AcknowledgeAsync().ConfigureAwait(false);
        }
    }
}
