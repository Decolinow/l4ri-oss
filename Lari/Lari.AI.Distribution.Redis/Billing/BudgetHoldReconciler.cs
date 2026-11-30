using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Billing.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Distribution.Redis.Billing;

/// <summary>
/// Every <see cref="RedisBudgetHoldLayerOptions.ReconcileInterval"/>, under the lock <c>budget-hold-reconcile</c> so one replica runs it, compares the live
/// holds of the durable store and of Redis for the tenants this process touched. The durable list is read first, so a hold that is only there and
/// not expired lost its release in the queue and is released; a hold only in Redis (its mirror entry was dropped) is queued for mirroring. The
/// differences are counted (<c>lari.budget.holds.reconciled</c>). Skipped while the layer is degraded.
/// </summary>
public sealed class BudgetHoldReconciler : BackgroundService
{
    private readonly RedisFrontedBudgetReservationStore _layer;
    private readonly IBudgetReservationStore _durable;
    private readonly BudgetHoldMirrorQueue _queue;
    private readonly IDistributedLockService? _locks;
    private readonly RedisBudgetHoldLayerOptions _options;
    private readonly IBudgetHoldMetrics _metrics;
    private readonly ILogger<BudgetHoldReconciler>? _logger;
    private readonly TimeProvider _clock;

    /// <summary>Creates the reconciler.</summary>
    /// <param name="layer">The Redis layer whose live holds are compared.</param>
    /// <param name="durable">The durable hold store.</param>
    /// <param name="queue">The mirror queue that supplies the tenants to walk and receives the repair entries.</param>
    /// <param name="options">Supplies <see cref="RedisBudgetHoldLayerOptions.ReconcileInterval"/>; the defaults when <see langword="null"/>.</param>
    /// <param name="locks">Makes one replica run each pass; every replica runs it when <see langword="null"/>.</param>
    /// <param name="metrics">Counts the repaired differences; no metrics when <see langword="null"/>.</param>
    /// <param name="logger">Receives warnings about failed passes; no logging when <see langword="null"/>.</param>
    /// <param name="clock">Time source; <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    public BudgetHoldReconciler(
        RedisFrontedBudgetReservationStore layer,
        IBudgetReservationStore durable,
        BudgetHoldMirrorQueue queue,
        RedisBudgetHoldLayerOptions? options = null,
        IDistributedLockService? locks = null,
        IBudgetHoldMetrics? metrics = null,
        ILogger<BudgetHoldReconciler>? logger = null,
        TimeProvider? clock = null)
    {
        _layer = layer;
        _durable = durable;
        _queue = queue;
        _locks = locks;
        _options = options ?? new RedisBudgetHoldLayerOptions();
        _metrics = metrics ?? IBudgetHoldMetrics.None;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Runs a reconciliation pass on a periodic timer until the host stops; a failed pass is logged and the next one tries again.</summary>
    /// <param name="stoppingToken">Signals that the host is stopping.</param>
    /// <returns>A task that completes when the timer loop ends.</returns>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_options.ReconcileInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await ReconcileAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger?.LogWarning(exception, "The budget hold reconciliation pass failed; the next pass tries again.");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>One pass over the tenants this process touched; returns the number of differences repaired.</summary>
    internal async Task<int> ReconcileAsync(CancellationToken cancellationToken)
    {
        if (_layer.IsDegraded)
        {
            return 0;
        }

        IDistributedLockHandle? handle = null;
        if (_locks is not null)
        {
            handle = await _locks.AcquireLockAsync("budget-hold-reconcile", _options.ReconcileInterval, cancellationToken).ConfigureAwait(false);
            if (handle is null)
            {
                return 0;
            }
        }

        var repaired = 0;
        try
        {
            foreach (var tenant in _queue.KnownTenants)
            {
                var now = _clock.GetUtcNow();
                var durable = await _durable.ListLiveAsync(tenant, now, cancellationToken).ConfigureAwait(false);
                var redis = await _layer.ListRedisAsync(tenant, now, cancellationToken).ConfigureAwait(false);
                if (redis is null)
                {
                    // Redis has no marker for the tenant (it was flushed): the next call reloads it from the durable store.
                    continue;
                }

                var redisIds = redis.Select(hold => hold.Id).ToHashSet();
                var durableIds = durable.Select(hold => hold.Id).ToHashSet();
                foreach (var hold in durable.Where(hold => !redisIds.Contains(hold.Id) && hold.ExpiresAt > now.AddSeconds(2)))
                {
                    await _durable.ReleaseAsync(tenant, hold.Id, cancellationToken).ConfigureAwait(false);
                    _metrics.Reconciled("released_durable", 1);
                    repaired++;
                }

                foreach (var hold in redis.Where(hold => !durableIds.Contains(hold.Id) && !_queue.HasPendingHold(hold.Id)))
                {
                    _queue.Enqueue(new BudgetHoldMirrorQueue.Entry { Kind = BudgetHoldMirrorQueue.Kind.Hold, TenantId = tenant, HoldId = hold.Id, Hold = hold });
                    _metrics.Reconciled("mirrored", 1);
                    repaired++;
                }

                if (durable.Count == 0 && redis.Count == 0)
                {
                    _queue.Forget(tenant);
                }
            }
        }
        finally
        {
            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }
        }

        return repaired;
    }
}
