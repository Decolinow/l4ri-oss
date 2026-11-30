using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Distribution.Redis.Billing;

/// <summary>
/// Applies the queued holds, releases and extensions of the Redis layer to the durable store every <see cref="RedisBudgetHoldLayerOptions.FlushInterval"/>.
/// The durable write is a plain upsert or delete (no constraint evaluation: Redis already decided). An entry that fails stops the batch (the durable
/// store is down: the rest stays queued, bounded, oldest dropped and counted) and is dropped after three failures so one poisoned row cannot block the queue.
/// </summary>
public sealed class BudgetHoldMirrorService : BackgroundService
{
    private const int MaxAttempts = 3;

    private readonly BudgetHoldMirrorQueue _queue;
    private readonly IBudgetReservationStore _durable;
    private readonly RedisBudgetHoldLayerOptions _options;
    private readonly IBudgetHoldMetrics _metrics;
    private readonly ILogger<BudgetHoldMirrorService>? _logger;

    /// <summary>Creates the service.</summary>
    /// <param name="queue">The queue to drain.</param>
    /// <param name="durable">The durable hold store the entries are applied to.</param>
    /// <param name="options">Supplies <see cref="RedisBudgetHoldLayerOptions.FlushInterval"/>; the defaults when <see langword="null"/>.</param>
    /// <param name="metrics">Counts dropped entries; no metrics when <see langword="null"/>.</param>
    /// <param name="logger">Receives warnings about failing entries; no logging when <see langword="null"/>.</param>
    public BudgetHoldMirrorService(
        BudgetHoldMirrorQueue queue,
        IBudgetReservationStore durable,
        RedisBudgetHoldLayerOptions? options = null,
        IBudgetHoldMetrics? metrics = null,
        ILogger<BudgetHoldMirrorService>? logger = null)
    {
        _queue = queue;
        _durable = durable;
        _options = options ?? new RedisBudgetHoldLayerOptions();
        _metrics = metrics ?? IBudgetHoldMetrics.None;
        _logger = logger;
    }

    /// <summary>Flushes the queue on a periodic timer until the host stops; a flush failure is logged and does not stop the loop.</summary>
    /// <param name="stoppingToken">Signals that the host is stopping.</param>
    /// <returns>A task that completes when the timer loop ends.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.FlushInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await FlushAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown: what is still queued is rebuilt from Redis by the reconciler of the next start (holds lapse by themselves).
        }
    }

    /// <summary>Applies the entries queued now; returns how many were applied or dropped.</summary>
    internal async Task<int> FlushAsync(CancellationToken cancellationToken)
    {
        var done = 0;
        foreach (var entry in _queue.Snapshot())
        {
            try
            {
                switch (entry.Kind)
                {
                    case BudgetHoldMirrorQueue.Kind.Hold when entry.Hold is { } hold:
                        // Idempotent: a retry after a write that succeeded but was not acknowledged must not collide with its own row.
                        await _durable.ReleaseAsync(hold.TenantId, hold.Id, cancellationToken).ConfigureAwait(false);
                        await _durable.TryHoldAsync(hold, [], BudgetHoldMode.Exact, 0m, cancellationToken).ConfigureAwait(false);
                        break;
                    case BudgetHoldMirrorQueue.Kind.Release:
                        await _durable.ReleaseAsync(entry.TenantId, entry.HoldId, cancellationToken).ConfigureAwait(false);
                        break;
                    case BudgetHoldMirrorQueue.Kind.Extend when entry.ExpiresAt is { } expiresAt:
                        await _durable.ExtendAsync(entry.TenantId, entry.HoldId, expiresAt, cancellationToken).ConfigureAwait(false);
                        break;
                }

                _queue.Complete(entry);
                done++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                entry.Attempts++;
                if (entry.Attempts >= MaxAttempts)
                {
                    _queue.Complete(entry);
                    _metrics.MirrorDropped(1);
                    _logger?.LogWarning(exception, "A budget hold mirror entry ({Kind}) failed {Attempts} times and was dropped; the reconciler repairs the difference.", entry.Kind, entry.Attempts);
                    done++;
                    continue;
                }

                _logger?.LogWarning(exception, "The durable budget hold store did not take a mirror entry; {Queued} entries wait for the next flush.", _queue.Count);
                break;
            }
        }

        return done;
    }
}
