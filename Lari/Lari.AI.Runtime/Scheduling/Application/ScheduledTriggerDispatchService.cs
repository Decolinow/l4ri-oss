using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Scheduling.Application;

/// <summary>
/// Dispatches registered scheduled triggers for active tenants whose owning
/// module is enabled. Each trigger/tenant pair is isolated so one failure
/// cannot stop unrelated scheduled work.
/// </summary>
public sealed class ScheduledTriggerDispatchService(
    IEnumerable<IScheduledTrigger> triggers,
    ITenantStore tenantStore,
    IModuleEnablementStore moduleEnablementStore,
    TimeProvider timeProvider,
    ILogger<ScheduledTriggerDispatchService> logger,
    IDistributedLockService? lockService = null) : BackgroundService
{
    private readonly ScheduledTriggerState[] _states = CreateStates(triggers, timeProvider);
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ITenantStore _tenantStore = tenantStore;
    private readonly IModuleEnablementStore _moduleEnablementStore = moduleEnablementStore;
    private readonly ILogger<ScheduledTriggerDispatchService> _logger = logger;
    private readonly IDistributedLockService? _lockService = lockService;

    /// <summary>
    /// Executes one due pass. This is also the deterministic seam used by
    /// tests and by hosts that want to drive the dispatcher manually.
    /// </summary>
    public async Task DispatchDueAsync(CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();

        foreach (var state in _states)
        {
            if (state.NextRunAt > now)
            {
                continue;
            }

            // Advance before invoking user code. A slow or failing trigger
            // must not be re-entered by the next timer tick immediately.
            state.NextRunAt = now.Add(state.Trigger.Interval);

            IReadOnlyList<Tenant> tenants;
            try
            {
                tenants = await _tenantStore.ListAsync(
                    includeDeleted: false,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Scheduled trigger {Trigger} could not enumerate tenants",
                    state.Trigger.TriggerName);
                continue;
            }

            foreach (var tenant in tenants)
            {
                await DispatchForTenantAsync(state.Trigger, tenant.Id, cancellationToken);
            }
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_states.Length == 0)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
            return;
        }

        using var timer = new PeriodicTimer(GetPollingInterval(), _timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await DispatchDueAsync(stoppingToken);
        }
    }

    private async Task DispatchForTenantAsync(
        IScheduledTrigger trigger,
        string tenantId,
        CancellationToken cancellationToken)
    {
        ModuleEnablementRecord enablement;
        try
        {
            enablement = await _moduleEnablementStore.GetAsync(
                tenantId,
                trigger.ModuleName,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Scheduled trigger {Trigger} could not read module {Module} enablement for tenant {Tenant}",
                trigger.TriggerName,
                trigger.ModuleName,
                tenantId);
            return;
        }

        if (!enablement.IsEnabled)
        {
            return;
        }

        // Hosts poll the same schedule, so each trigger/tenant pass runs only on
        // the instance that holds its distributed lock. Without a real lock
        // service (the default no-op registration) every instance runs the pass.
        IDistributedLockHandle? lease = null;
        if (_lockService is not null)
        {
            try
            {
                lease = await _lockService.AcquireLockAsync(
                    $"scheduled-trigger:{trigger.TriggerName}:{tenantId}",
                    trigger.Interval,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogError(
                    exception,
                    "Scheduled trigger {Trigger} could not acquire its lock for tenant {Tenant}; skipping this pass",
                    trigger.TriggerName,
                    tenantId);
                return;
            }

            if (lease is null)
            {
                _logger.LogDebug(
                    "Scheduled trigger {Trigger} for tenant {Tenant} is held by another instance; skipping this pass",
                    trigger.TriggerName,
                    tenantId);
                return;
            }
        }

        try
        {
            await trigger.RunAsync(tenantId, cancellationToken);
            _logger.LogDebug(
                "Scheduled trigger {Trigger} completed for tenant {Tenant}",
                trigger.TriggerName,
                tenantId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Scheduled trigger {Trigger} failed for tenant {Tenant}; continuing with other scheduled work",
                trigger.TriggerName,
                tenantId);
        }
        finally
        {
            if (lease is not null)
            {
                await ReleaseLeaseAsync(lease, trigger, tenantId);
            }
        }
    }

    private async Task ReleaseLeaseAsync(
        IDistributedLockHandle lease,
        IScheduledTrigger trigger,
        string tenantId)
    {
        try
        {
            await lease.ReleaseAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            // The lock expires on its own; a failed release only delays the next pass.
            _logger.LogWarning(
                exception,
                "Could not release the lock for scheduled trigger {Trigger} tenant {Tenant}; it expires on its own.",
                trigger.TriggerName,
                tenantId);
        }
    }

    private TimeSpan GetPollingInterval()
        => _states
            .Select(state => state.Trigger.Interval)
            .Aggregate(TimeSpan.MaxValue, Min);

    private static TimeSpan Min(TimeSpan left, TimeSpan right)
        => left <= right ? left : right;

    private static ScheduledTriggerState[] CreateStates(
        IEnumerable<IScheduledTrigger> triggers,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(triggers);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var now = timeProvider.GetUtcNow();
        return triggers
            .Select(trigger =>
            {
                Validate(trigger);
                return new ScheduledTriggerState(trigger, now.Add(trigger.Interval));
            })
            .ToArray();
    }

    private static void Validate(IScheduledTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);

        if (string.IsNullOrWhiteSpace(trigger.TriggerName))
        {
            throw new ArgumentException(
                "A scheduled trigger must have a name.",
                nameof(trigger));
        }

        if (string.IsNullOrWhiteSpace(trigger.ModuleName))
        {
            throw new ArgumentException(
                "A scheduled trigger must declare its owning module.",
                nameof(trigger));
        }

        if (trigger.Interval <= TimeSpan.Zero
            || trigger.Interval == Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(
                nameof(trigger),
                trigger.Interval,
                "A scheduled trigger interval must be positive and finite.");
        }
    }

    private sealed class ScheduledTriggerState(
        IScheduledTrigger trigger,
        DateTimeOffset nextRunAt)
    {
        public IScheduledTrigger Trigger { get; } = trigger;
        public DateTimeOffset NextRunAt { get; set; } = nextRunAt;
    }
}
