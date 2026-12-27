using System.Collections.Concurrent;
using Lari.AI.Core.Identity.Configuration;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Modules.Ports;
using Lari.AI.Core.Scheduling.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Scheduling.Infrastructure;
using Lari.AI.Runtime.Shared.Concurrency;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Scheduling.Application;

/// <summary>
/// Dispatches registered scheduled triggers for active tenants whose owning
/// module is enabled. Each trigger/tenant pair is isolated so one failure
/// cannot stop unrelated scheduled work: tenants of a trigger run side by side
/// (up to <see cref="ScheduledTriggerDispatchOptions.MaxParallelism"/>), a run
/// still going is not started again, and the timer does not wait for it.
/// Daily triggers follow each tenant's time zone (see <see cref="IDailyScheduledTrigger"/>).
/// </summary>
public sealed class ScheduledTriggerDispatchService(
    IEnumerable<IScheduledTrigger> triggers,
    ITenantStore tenantStore,
    IModuleEnablementStore moduleEnablementStore,
    TimeProvider timeProvider,
    ILogger<ScheduledTriggerDispatchService> logger,
    IDistributedLockService? lockService = null,
    IScheduledTriggerRunStore? runStore = null,
    ScheduledTriggerDispatchOptions? options = null,
    IEnumerable<IDailyScheduledTrigger>? dailyTriggers = null,
    ISystemSettingsStore? settingsStore = null) : BackgroundService
{
    private readonly IScheduledTriggerRunStore _runStore = runStore ?? new InMemoryScheduledTriggerRunStore();
    private readonly ScheduledTriggerDispatchOptions _options = Validate(options ?? new ScheduledTriggerDispatchOptions());
    private readonly ScheduledTriggerState[] _states = CreateStates(
        triggers,
        dailyTriggers ?? [],
        timeProvider,
        (runStore ?? InMemoryFallback).IsDurable,
        Validate(options ?? new ScheduledTriggerDispatchOptions()).MaxParallelism);
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ITenantStore _tenantStore = tenantStore;
    private readonly IModuleEnablementStore _moduleEnablementStore = moduleEnablementStore;
    private readonly ILogger<ScheduledTriggerDispatchService> _logger = logger;
    private readonly IDistributedLockService? _lockService = lockService;
    private readonly ISystemSettingsStore? _settingsStore = settingsStore;
    private readonly DateTimeOffset _startedAt = timeProvider.GetUtcNow();
    private static readonly TimeSpan DailyPollingInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DailyLockExpiry = TimeSpan.FromMinutes(5);
    private static readonly IScheduledTriggerRunStore InMemoryFallback = new InMemoryScheduledTriggerRunStore();
    private const int MaxErrorCharacters = 500;

    /// <summary>
    /// Executes one due pass and returns when the runs it started have ended. A
    /// tenant whose run of a trigger is still going from an earlier pass is
    /// skipped. This is also the deterministic seam used by tests and by hosts
    /// that want to drive the dispatcher manually.
    /// </summary>
    public async Task DispatchDueAsync(CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var due = new List<ScheduledTriggerState>();

        foreach (var state in _states)
        {
            if (state.NextRunAt > now + (state.Interval is { } every ? JitterTolerance(every) : TimeSpan.Zero))
            {
                continue;
            }

            // Advance before invoking user code. A slow or failing trigger
            // must not be re-entered by the next timer tick immediately.
            // A daily trigger is looked at on every pass: whether it is due depends on the tenant.
            state.NextRunAt = state.Interval is { } interval ? now.Add(interval) : now;
            due.Add(state);
        }

        if (due.Count == 0)
        {
            return;
        }

        // Every due trigger runs in its own task, so a slow one does not delay the rest.
        await Task.WhenAll(due.Select(state => DispatchTriggerAsync(state, cancellationToken)));
    }

    // The timer ticks on a fixed grid but each tick is handled with a different delay, so a tick handled sooner than the one before
    // would find its trigger a few milliseconds early and skip a whole interval. A trigger this close to due is due.
    private static TimeSpan JitterTolerance(TimeSpan interval)
        => TimeSpan.FromTicks(Math.Min(interval.Ticks / 100, TimeSpan.TicksPerSecond));

    private async Task DispatchTriggerAsync(ScheduledTriggerState state, CancellationToken cancellationToken)
    {
        var trigger = state;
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
                trigger.TriggerName);
            return;
        }

        var runs = new List<Task>();
        // A suspended tenant publishes nothing and pays for nothing until it is active again.
        foreach (var tenant in tenants.Where(tenant => tenant.Status == TenantStatus.Active))
        {
            if (!state.InFlight.TryAdd(tenant.Id, true))
            {
                _logger.LogDebug(
                    "Scheduled trigger {Trigger} for tenant {Tenant} is still running from an earlier pass; skipping this pass",
                    trigger.TriggerName,
                    tenant.Id);
                continue;
            }

            runs.Add(DispatchInSlotAsync(state, tenant.Id, cancellationToken));
        }

        await Task.WhenAll(runs);
    }

    private async Task DispatchInSlotAsync(ScheduledTriggerState state, string tenantId, CancellationToken cancellationToken)
    {
        try
        {
            await state.Slots.WaitAsync(cancellationToken);
            try
            {
                await DispatchForTenantAsync(state, tenantId, cancellationToken);
            }
            finally
            {
                state.Slots.Release();
            }
        }
        finally
        {
            state.InFlight.TryRemove(tenantId, out _);
        }
    }

    // The timer does not await a pass, so a failure that escapes it is logged here and the next tick still comes.
    private async Task RunPassAsync(CancellationToken cancellationToken)
    {
        try
        {
            await DispatchDueAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "A scheduled trigger pass failed");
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

        if (_lockService is null || _lockService is NoOpDistributedLockService)
        {
            _logger.LogWarning(
                "Scheduled triggers run without a shared distributed lock: with more than one replica every replica runs each trigger. Register a shared lock service (for example Redis) before scaling out.");
        }

        if (!_runStore.IsDurable && _states.Any(state => state.Daily is not null))
        {
            _logger.LogWarning(
                "Daily scheduled triggers run without a durable run store: a time that had already passed when the process started is not run. Register a durable run store to run it on the same day.");
        }

        using var timer = new PeriodicTimer(GetPollingInterval(), _timeProvider);
        var passes = new List<Task>();
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                passes.RemoveAll(pass => pass.IsCompleted);
                passes.Add(RunPassAsync(stoppingToken));
            }
        }
        finally
        {
            await Task.WhenAll(passes);
        }
    }

    private async Task DispatchForTenantAsync(
        ScheduledTriggerState trigger,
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

        DateTimeOffset? dayStart = null;
        if (trigger.Daily is { } daily)
        {
            dayStart = await DueDayStartAsync(daily, tenantId, cancellationToken);
            if (dayStart is null)
            {
                return;
            }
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
                    trigger.Interval ?? DailyLockExpiry,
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
            await RunGuardedAsync(trigger, tenantId, dayStart, lease, cancellationToken);
        }
        finally
        {
            if (lease is not null)
            {
                await ReleaseLeaseAsync(lease, trigger, tenantId);
            }
        }
    }

    /// <summary>The start of the tenant's local day when the trigger's time has come on it, otherwise <c>null</c>.</summary>
    private async Task<DateTimeOffset?> DueDayStartAsync(
        IDailyScheduledTrigger trigger,
        string tenantId,
        CancellationToken cancellationToken)
    {
        var zone = TimeZoneInfo.Utc;
        if (_settingsStore is not null)
        {
            try
            {
                var settings = await _settingsStore.GetAsync(tenantId, cancellationToken);
                zone = TimeZoneInfo.FindSystemTimeZoneById(settings.Presentation.TimeZone);
            }
            catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                // A zone the host cannot resolve keeps the trigger on UTC.
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A settings store that is down must not run the trigger at the wrong hour: the next pass asks again.
                _logger.LogError(
                    exception,
                    "Scheduled trigger {Trigger} could not read the time zone of tenant {Tenant}; skipping this pass",
                    trigger.TriggerName,
                    tenantId);
                return null;
            }
        }

        var now = _timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        if (!trigger.Days.Contains(today.DayOfWeek))
        {
            return null;
        }

        var due = InstantOf(today, trigger.LocalTime, zone);
        if (now < due || (!_runStore.IsDurable && due < _startedAt))
        {
            return null;
        }

        return InstantOf(today, TimeOnly.MinValue, zone);
    }

    // A time skipped by daylight saving is the first instant after the gap; a repeated time is its first occurrence.
    private static DateTimeOffset InstantOf(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(1);
        }

        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    private async Task RunGuardedAsync(
        ScheduledTriggerState trigger,
        string tenantId,
        DateTimeOffset? dayStart,
        IDistributedLockHandle? lease,
        CancellationToken cancellationToken)
    {
        // Read and write the last run while the lock is held: of several replicas
        // whose passes fall in the same interval, only the first one finds it due.
        var started = _timeProvider.GetUtcNow();
        try
        {
            var claimed = dayStart is { } notBefore
                ? await _runStore.TryClaimSinceAsync(trigger.TriggerName, tenantId, started, notBefore, cancellationToken)
                : await _runStore.TryClaimAsync(trigger.TriggerName, tenantId, started, trigger.Interval!.Value - JitterTolerance(trigger.Interval!.Value), cancellationToken);
            if (!claimed)
            {
                _logger.LogDebug(
                    "Scheduled trigger {Trigger} for tenant {Tenant} already ran within its interval or day; skipping this pass",
                    trigger.TriggerName,
                    tenantId);
                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogError(
                exception,
                "Scheduled trigger {Trigger} could not read or record its last run for tenant {Tenant}; skipping this pass",
                trigger.TriggerName,
                tenantId);
            return;
        }

        var outcome = ScheduledTriggerOutcome.Succeeded;
        string? error = null;
        using var timeout = new CancellationTokenSource(_options.ExecutionTimeout, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            if (lease is null)
            {
                await trigger.RunAsync(tenantId, linked.Token);
            }
            else
            {
                var stillHeld = await DistributedLockRenewal.RunWithRenewalAsync(
                    lease,
                    _timeProvider,
                    token => trigger.RunAsync(tenantId, token),
                    linked.Token);
                if (!stillHeld)
                {
                    outcome = ScheduledTriggerOutcome.LockLost;
                    error = "The lock was lost while the trigger was running.";
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            outcome = ScheduledTriggerOutcome.TimedOut;
            error = $"The trigger exceeded its time limit of {_options.ExecutionTimeout}.";
        }
        catch (Exception exception)
        {
            outcome = ScheduledTriggerOutcome.Failed;
            // The stored text is shown on the status screen: no credentials, and no unbounded response body.
            error = SensitiveText.RedactAndCap(exception.Message, MaxErrorCharacters).Text;
            _logger.LogError(
                exception,
                "Scheduled trigger {Trigger} failed for tenant {Tenant}; continuing with other scheduled work",
                trigger.TriggerName,
                tenantId);
        }

        var finished = _timeProvider.GetUtcNow();
        ScheduledTriggerMetrics.Record(trigger.TriggerName, outcome, finished - started);
        if (outcome is ScheduledTriggerOutcome.TimedOut or ScheduledTriggerOutcome.LockLost)
        {
            _logger.LogWarning(
                "Scheduled trigger {Trigger} for tenant {Tenant} ended as {Outcome}: {Error}",
                trigger.TriggerName,
                tenantId,
                outcome,
                error);
        }
        else if (outcome == ScheduledTriggerOutcome.Succeeded)
        {
            _logger.LogDebug(
                "Scheduled trigger {Trigger} completed for tenant {Tenant}",
                trigger.TriggerName,
                tenantId);
        }

        try
        {
            await _runStore.SaveAsync(
                new ScheduledTriggerRunRecord(trigger.TriggerName, tenantId, started, finished, outcome, error),
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Could not record the result of scheduled trigger {Trigger} for tenant {Tenant}",
                trigger.TriggerName,
                tenantId);
        }
    }

    private async Task ReleaseLeaseAsync(
        IDistributedLockHandle lease,
        ScheduledTriggerState trigger,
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
            .Select(state => state.Interval ?? DailyPollingInterval)
            .Aggregate(TimeSpan.MaxValue, Min);

    private static TimeSpan Min(TimeSpan left, TimeSpan right)
        => left <= right ? left : right;

    private static ScheduledTriggerState[] CreateStates(
        IEnumerable<IScheduledTrigger> triggers,
        IEnumerable<IDailyScheduledTrigger> dailyTriggers,
        TimeProvider timeProvider,
        bool durableStore,
        int maxParallelism)
    {
        ArgumentNullException.ThrowIfNull(triggers);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var now = timeProvider.GetUtcNow();
        var intervalStates = triggers
            .Select(trigger =>
            {
                Validate(trigger);

                // With a durable run store the stored last run decides whether a pass is due, so a restart
                // does not push a long-interval trigger further away; otherwise wait one interval.
                return new ScheduledTriggerState(
                    trigger.TriggerName, trigger.ModuleName, trigger.RunAsync, trigger.Interval, null,
                    durableStore ? now : now.Add(trigger.Interval), maxParallelism);
            })
            .ToArray();
        var dailyStates = dailyTriggers
            .Select(trigger =>
            {
                Validate(trigger);
                return new ScheduledTriggerState(
                    trigger.TriggerName, trigger.ModuleName, trigger.RunAsync, null, trigger, now, maxParallelism);
            })
            .ToArray();

        // The name keys the lock and the last run, so a daily trigger cannot share one.
        var names = new HashSet<string>(intervalStates.Select(state => state.TriggerName), StringComparer.Ordinal);
        foreach (var state in dailyStates)
        {
            if (!names.Add(state.TriggerName))
            {
                throw new ArgumentException($"More than one scheduled trigger is named '{state.TriggerName}'.", nameof(dailyTriggers));
            }
        }

        return [.. intervalStates, .. dailyStates];
    }

    private static void Validate(IDailyScheduledTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);

        if (string.IsNullOrWhiteSpace(trigger.TriggerName) || string.IsNullOrWhiteSpace(trigger.ModuleName))
        {
            throw new ArgumentException("A scheduled trigger must have a name and declare its owning module.", nameof(trigger));
        }

        if (trigger.Days is not { Count: > 0 })
        {
            throw new ArgumentException($"Daily trigger '{trigger.TriggerName}' has no day to run on.", nameof(trigger));
        }
    }

    private static ScheduledTriggerDispatchOptions Validate(ScheduledTriggerDispatchOptions options)
    {
        if (options.MaxParallelism < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxParallelism, "MaxParallelism must be at least 1.");
        }

        if (options.ExecutionTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), options.ExecutionTimeout, "ExecutionTimeout must be positive.");
        }

        return options;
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
        string triggerName,
        string moduleName,
        Func<string, CancellationToken, Task> run,
        TimeSpan? interval,
        IDailyScheduledTrigger? daily,
        DateTimeOffset nextRunAt,
        int maxParallelism)
    {
        public string TriggerName { get; } = triggerName;
        public string ModuleName { get; } = moduleName;
        public Func<string, CancellationToken, Task> RunAsync { get; } = run;

        /// <summary>The interval of an interval trigger; <c>null</c> for a daily one.</summary>
        public TimeSpan? Interval { get; } = interval;
        public IDailyScheduledTrigger? Daily { get; } = daily;
        public DateTimeOffset NextRunAt { get; set; } = nextRunAt;

        /// <summary>The tenants whose run of this trigger is waiting for a slot or going.</summary>
        public ConcurrentDictionary<string, bool> InFlight { get; } = new(StringComparer.Ordinal);

        // Never disposed: a SemaphoreSlim holds nothing to release unless its wait handle is asked for.
        public SemaphoreSlim Slots { get; } = new(maxParallelism);
    }
}
