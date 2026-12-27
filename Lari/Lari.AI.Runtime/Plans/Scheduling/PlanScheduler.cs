using System.Collections.Concurrent;
using Lari.AI.Core.Identity.Domain;
using Lari.AI.Core.Identity.Ports;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Plans.Ports;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Runtime.Plans.Verification;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Plans.Scheduling;

/// <summary>
/// Advances work plans: releases tasks, starts and watches their runs, asks for verification and replanning, and applies pauses and
/// limits. All state is in the plan: a node holds a lease while it advances one, and another node goes on from the stored plan.
/// Every write is a compare-and-set, and the run id is stored before its run starts.
/// </summary>
public sealed class PlanScheduler : BackgroundService
{
    private sealed record Change(WorkPlan Plan, params PlanEvent[] Events);

    private readonly IWorkPlanStore _store;
    private readonly IPlanRunExecutor _executor;
    private readonly PlanSchedulingOptions _options;
    private readonly TimeProvider _time;
    private readonly IPlanTaskVerifier? _verifier;
    private readonly IPlanReplanner? _replanner;
    private readonly IPlanUpdateNotifier? _notifier;
    private readonly IDistributedLockService? _locks;
    private readonly ILogger<PlanScheduler>? _logger;
    private readonly IUserPreferencesStore? _preferences;
    private readonly IUserAccessStore? _users;
    private readonly string _owner = $"{Environment.MachineName}:{Guid.NewGuid():N}";
    private readonly ConcurrentDictionary<string, Task> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _checkFailures = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _resources = new(1, 1);

    /// <summary>Creates the scheduler. Without a verifier a task is only done by a person; without a replanner a failure pauses the plan.</summary>
    public PlanScheduler(IWorkPlanStore store, IPlanRunExecutor executor, PlanSchedulingOptions options, TimeProvider? timeProvider = null,
        IPlanTaskVerifier? verifier = null, IPlanReplanner? replanner = null, IPlanUpdateNotifier? notifier = null,
        IDistributedLockService? locks = null, ILogger<PlanScheduler>? logger = null, IUserPreferencesStore? preferences = null,
        IUserAccessStore? users = null)
    {
        _preferences = preferences;
        _users = users;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _time = timeProvider ?? TimeProvider.System;
        _verifier = verifier;
        _replanner = replanner;
        _notifier = notifier;
        _locks = locks;
        _logger = logger;
    }

    private DateTimeOffset Now => _time.GetUtcNow();

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                try
                {
                    await SweepAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger?.LogError(exception, "Plan sweep failed.");
                }

                await Task.Delay(_options.PollInterval, _time, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    /// <summary>One sweep, waiting for every plan it took.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        await SweepAsync(cancellationToken);
        await Task.WhenAll(_inFlight.Values);
    }

    private async Task SweepAsync(CancellationToken cancellationToken)
    {
        foreach (var (planId, _) in _inFlight.Where(t => t.Value.IsCompleted).ToList())
        {
            _inFlight.TryRemove(planId, out var _);
        }

        foreach (var plan in await _store.ListRunnableAsync(Now, _options.MaxPlansPerSweep, cancellationToken))
        {
            if ((_inFlight.TryGetValue(plan.PlanId, out var busy) && !busy.IsCompleted)
                || !await _store.TryAcquireLeaseAsync(plan.TenantId, plan.PlanId, _owner, _options.LeaseDuration, Now, cancellationToken))
            {
                continue;
            }

            // A slow check of one plan must not hold the others back.
            _inFlight[plan.PlanId] = Task.Run(() => LeasedTickAsync(plan, cancellationToken), CancellationToken.None);
        }
    }

    private async Task LeasedTickAsync(WorkPlanRef plan, CancellationToken cancellationToken)
    {
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var done = new CancellationTokenSource();
        var renewal = RenewAsync(plan, lost, done.Token);
        try
        {
            await TickAsync(plan, lost.Token);
        }
        catch (OperationCanceledException) when (lost.IsCancellationRequested)
        {
            // Shutting down, or another node holds the plan now.
        }
        catch (Exception exception)
        {
            _logger?.LogError(exception, "Plan {PlanId} could not be advanced.", plan.PlanId);
        }
        finally
        {
            await done.CancelAsync();
            await renewal;
            await _store.ReleaseLeaseAsync(plan.TenantId, plan.PlanId, _owner, CancellationToken.None);
        }
    }

    private async Task RenewAsync(WorkPlanRef plan, CancellationTokenSource lost, CancellationToken done)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_options.LeaseDuration / 3, _time, done);
                if (!await _store.RenewLeaseAsync(plan.TenantId, plan.PlanId, _owner, _options.LeaseDuration, Now, done))
                {
                    await lost.CancelAsync();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The tick ended.
        }
    }

    private ValueTask<WorkPlan?> ReadAsync(WorkPlanRef plan, CancellationToken cancellationToken)
        => _store.GetAsync(plan.TenantId, plan.PlanId, cancellationToken);

    // Applies a change to the latest version; returns null when the change no longer applies.
    private async Task<WorkPlan?> MutateAsync(WorkPlanRef plan, Func<WorkPlan, Change?> change, CancellationToken cancellationToken)
    {
        for (var tries = 0; tries < 10; tries++)
        {
            if (await ReadAsync(plan, cancellationToken) is not { } current || change(current) is not { } next) return null;
            if (await _store.TryUpdateAsync(next.Plan, current.Version, cancellationToken) is not { } stored) continue;
            foreach (var planEvent in next.Events)
            {
                await _store.AppendEventAsync(planEvent, cancellationToken);
            }

            if (_notifier is not null)
            {
                var changed = stored.Tasks.Where(t => t != current.FindTask(t.Id)).Select(t => t.Id).ToList();
                await _notifier.PlanUpdatedAsync(stored.TenantId, stored.Id, stored.Version, changed, cancellationToken);
            }

            return stored;
        }

        return null;
    }

    private PlanEvent Event(WorkPlan plan, PlanEventKind kind, string summary, string? taskId = null)
        => new(plan.TenantId, plan.Id, kind, Now, summary) { TaskId = taskId };

    private async Task TickAsync(WorkPlanRef reference, CancellationToken cancellationToken)
    {
        if (await ReadAsync(reference, cancellationToken) is not { } plan) return;
        if (plan.StopRunningRequested)
        {
            await StopAsync(reference, plan, cancellationToken);
            return;
        }

        if (plan.IsTerminal) return;

        foreach (var task in plan.Tasks.Where(t => t.Status is PlanTaskStatus.Running or PlanTaskStatus.WaitingForInput))
        {
            await ObserveAsync(reference, task.Id, cancellationToken);
        }

        // After the runs that ended were charged, and before anything new starts.
        await ApplyLimitsAsync(reference, cancellationToken);

        plan = await ReadAsync(reference, cancellationToken);
        foreach (var task in plan?.Tasks.Where(t => t.Status == PlanTaskStatus.Verifying) ?? [])
        {
            await VerifyAsync(reference, task.Id, cancellationToken);
        }

        await ReplanFailedAsync(reference, cancellationToken);
        await ReleaseAsync(reference, cancellationToken);
        await FinishAsync(reference, cancellationToken);
    }

    private async Task ApplyLimitsAsync(WorkPlanRef reference, CancellationToken cancellationToken)
        => await MutateAsync(reference, plan =>
        {
            if (plan.Status != WorkPlanStatus.Running || plan.Tasks.All(t => PlanTransitions.IsSettled(t.Status))) return null;
            PlanPausedReason? reason = plan.SpentUsd >= plan.Limits.MaxPlanCostUsd ? PlanPausedReason.Budget
                : plan.StartedAt is { } started && Now - started >= plan.Limits.MaxPlanDuration ? PlanPausedReason.Duration
                : null;
            // What runs finishes: each run already has its own cost cap.
            return reason is { } why
                ? new Change(plan.Pause(why, stopRunning: false, Now), Event(plan, PlanEventKind.LimitReached, $"Paused: {why} limit reached."))
                : null;
        }, cancellationToken);

    private async Task StopAsync(WorkPlanRef reference, WorkPlan plan, CancellationToken cancellationToken)
    {
        foreach (var task in plan.Tasks)
        {
            var active = task.Status is PlanTaskStatus.Running or PlanTaskStatus.WaitingForInput;
            if (task.Attempts.Count == 0 || task.Attempts[^1].RunIds.Count == 0 || !(active || task.Status == PlanTaskStatus.Cancelled)) continue;
            var runId = task.Attempts[^1].RunIds[^1];
            await _executor.CancelAsync(plan.TenantId, runId, cancellationToken);
            if (!active) continue;

            var snapshot = await _executor.ObserveAsync(plan, task, runId, cancellationToken);
            await MutateAsync(reference, current =>
                current.FindTask(task.Id) is { Status: PlanTaskStatus.Running or PlanTaskStatus.WaitingForInput } latest
                    ? new Change(Charge(current, latest.Interrupt(), runId, snapshot))
                    : null, cancellationToken);
        }

        await MutateAsync(reference, current => current.StopRunningRequested ? new Change(current.StopHandled(Now)) : null, cancellationToken);
    }

    // Stores the task with the cost and the executed writes of a run that stopped.
    private WorkPlan Charge(WorkPlan plan, PlanTask task, Guid runId, PlanRunSnapshot snapshot)
    {
        if (task.Attempts.Count > 0 && snapshot.CostUsd > 0)
        {
            var last = task.Attempts[^1];
            task = task with { Attempts = [.. task.Attempts.Take(task.Attempts.Count - 1), last with { CostUsd = last.CostUsd + snapshot.CostUsd }] };
        }

        if (!task.EffectsDone.Any(e => e.RunId == runId))
        {
            task = snapshot.Effects.Aggregate(task, (t, effect) => t.AddEffect(effect));
        }

        return plan.WithTask(task, Now) with { SpentUsd = plan.SpentUsd + snapshot.CostUsd };
    }

    private async Task ObserveAsync(WorkPlanRef reference, string taskId, CancellationToken cancellationToken)
    {
        if (await ReadAsync(reference, cancellationToken) is not { } plan
            || plan.FindTask(taskId) is not { Status: PlanTaskStatus.Running or PlanTaskStatus.WaitingForInput, OpenAttempt: { RunIds.Count: > 0 } attempt } task)
        {
            return;
        }

        var runId = attempt.RunIds[^1];
        var snapshot = await _executor.ObserveAsync(plan, task, runId, cancellationToken);
        var idle = Now - (snapshot.LastActivity ?? Now);
        var stalled = snapshot.State == PlanRunState.Running && idle >= plan.Limits.TaskStallTimeout;
        var unanswered = snapshot.State == PlanRunState.Waiting && idle >= plan.Limits.QuestionTimeout;
        if (stalled || unanswered || snapshot.State == PlanRunState.Lost) await _executor.CancelAsync(plan.TenantId, runId, cancellationToken);

        if (snapshot.State == PlanRunState.Capped && attempt.Continuations < plan.Limits.MaxContinuationsPerAttempt)
        {
            await ContinueAsync(reference, taskId, runId, snapshot, cancellationToken);
            return;
        }

        await MutateAsync(reference, current =>
        {
            if (current.FindTask(taskId) is not { Status: PlanTaskStatus.Running or PlanTaskStatus.WaitingForInput } latest
                || latest.OpenAttempt?.RunIds.LastOrDefault() != runId)
            {
                return null;
            }

            switch (snapshot.State)
            {
                case PlanRunState.Running when !stalled:
                    return latest.Status == PlanTaskStatus.WaitingForInput
                        ? new Change(current.WithTask(latest.ResumeFromInput(), Now))
                        : null;
                case PlanRunState.Waiting when unanswered:
                    return new Change(Charge(current, latest.Fail(TaskAttemptEndReason.Stalled, Now), runId, snapshot).RefreshReadiness(),
                        Event(current, PlanEventKind.LimitReached, "A question got no answer in time.", taskId));
                case PlanRunState.Waiting:
                    return latest.Status == PlanTaskStatus.Running
                        ? new Change(current.WithTask(latest.WaitForInput(), Now))
                        : null;
                case PlanRunState.Completed or PlanRunState.Capped:
                    var reported = latest.Outputs is null ? latest.Report(new PlanTaskOutputs(Clip(snapshot.Output))) : latest;
                    return new Change(Charge(current, reported.BeginVerification(), runId, snapshot),
                        Event(current, PlanEventKind.TaskReported, "The assignee finished; checking.", taskId));
                case PlanRunState.Cancelled:
                    return new Change(Charge(current, latest.Fail(TaskAttemptEndReason.CancelledByUser, Now), runId, snapshot).RefreshReadiness(),
                        Event(current, PlanEventKind.Cancelled, "The run was cancelled.", taskId));
                case PlanRunState.Failed when snapshot.BudgetExceeded:
                    var interrupted = Charge(current, latest.Interrupt(), runId, snapshot);
                    if (interrupted.Status == WorkPlanStatus.Running) interrupted = interrupted.Pause(PlanPausedReason.Budget, false, Now);
                    return new Change(interrupted, Event(current, PlanEventKind.LimitReached, "A spending budget stopped the run.", taskId));
                case PlanRunState.Failed when !snapshot.Retryable:
                    var failed = latest.BeginVerification().ApplyVerdict(PlanVerdict.NeedsRevision,
                        [new CriterionVerdict("run", false, Clip(snapshot.Error))], current.Limits.MaxAttemptsPerTask, Now);
                    return new Change(Charge(current, failed, runId, snapshot).RefreshReadiness(),
                        Event(current, PlanEventKind.TaskRetried, "The run failed; the attempt was used.", taskId));
                default:
                    // A provider error, a lost worker or a stall: the same attempt goes again.
                    var retries = latest.OpenAttempt!.InfraRetries;
                    var next = retries < current.Limits.MaxInfraRetries
                        ? latest.Defer(Now + Delay(retries, snapshot.RetryAfter))
                        : latest.Fail(stalled ? TaskAttemptEndReason.Stalled : TaskAttemptEndReason.WorkerLost, Now);
                    return new Change(Charge(current, next, runId, snapshot).RefreshReadiness(),
                        Event(current, PlanEventKind.TaskRetried,
                            stalled ? "The task made no progress." : "The run was lost or the provider failed.", taskId));
            }
        }, cancellationToken);
    }

    // The doubling backoff or the wait the provider asked for, whichever is longer; never past MaxRetryDelay.
    private TimeSpan Delay(int retries, TimeSpan? retryAfter)
    {
        var backoff = _options.RetryDelay.Ticks * (1L << Math.Min(retries, 20));
        return TimeSpan.FromTicks(Math.Min(_options.MaxRetryDelay.Ticks, Math.Max(backoff, retryAfter?.Ticks ?? 0)));
    }

    private static string Clip(string? text)
        => string.IsNullOrEmpty(text) ? "(no summary)"
            : text.Length > PlanConstants.MaxSummaryLength ? text[..PlanConstants.MaxSummaryLength] : text;

    private async Task ContinueAsync(WorkPlanRef reference, string taskId, Guid previous, PlanRunSnapshot snapshot, CancellationToken cancellationToken)
    {
        var runId = Guid.CreateVersion7();
        var stored = await MutateAsync(reference, current =>
        {
            if (current.FindTask(taskId) is not { Status: PlanTaskStatus.Running or PlanTaskStatus.WaitingForInput } latest
                || latest.OpenAttempt?.RunIds.LastOrDefault() != previous)
            {
                return null;
            }

            var charged = Charge(current, latest, previous, snapshot);
            return new Change(charged.WithTask(charged.FindTask(taskId)!.Continue(runId, snapshot.CappedBy), Now),
                Event(current, PlanEventKind.TaskStarted, "A run stopped at a limit is continued.", taskId));
        }, cancellationToken);

        if (stored?.FindTask(taskId) is { } task) await StartAsync(reference, stored, task, runId, previous, cancellationToken);
    }

    // As the runtime's notices: the owner's language, the product default when none was picked, English without a preferences store.
    private async ValueTask<string?> OwnerLanguageAsync(WorkPlan plan, CancellationToken cancellationToken)
    {
        if (_preferences is null) return null;
        try
        {
            var stored = await _preferences.GetAsync(plan.TenantId, plan.OwnerUserId, cancellationToken);
            return stored?.Values.GetValueOrDefault(UserPreferencesPolicy.LanguageKey) ?? UserPreferencesPolicy.DefaultLanguage;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "The language preference could not be read; the default language is used.");
            return UserPreferencesPolicy.DefaultLanguage;
        }
    }

    // The run id is already stored: a crash from here on shows as a lost run.
    private async Task StartAsync(
        WorkPlanRef reference, WorkPlan plan, PlanTask task, Guid runId, Guid? previous, CancellationToken cancellationToken, long? fromSequence = null)
    {
        bool started;
        try
        {
            var continues = previous is { } last && await _executor.CanContinueAsync(plan, task, last, cancellationToken);
            // A redo from a step gets the whole briefing again: the person may have changed the task.
            var language = await OwnerLanguageAsync(plan, cancellationToken);
            var input = !continues ? PlanBriefing.Fresh(plan, task, language)
                : fromSequence is null ? PlanBriefing.FollowUp(task, language)
                : PlanBriefing.Again(plan, task, language);
            started = await _executor.StartAsync(new PlanRunStart(plan, task, runId, input)
            {
                ContinuesRunId = continues ? previous : null,
                ContinuesFromSequence = continues ? fromSequence : null,
                MaxCostUsd = Math.Min(task.CostShareUsd ?? plan.RemainingUsd, plan.RemainingUsd)
            }, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "Task {TaskId} of plan {PlanId} could not start.", task.Id, plan.Id);
            await MutateAsync(reference, current => current.FindTask(task.Id) is { Status: PlanTaskStatus.Running, OpenAttempt: { } open } latest
                && open.RunIds.LastOrDefault() == runId
                    ? new Change(current.WithTask(open.InfraRetries < current.Limits.MaxInfraRetries
                        ? latest.Defer(Now + Delay(open.InfraRetries, ModelCallRetryPolicy.RetryAfterOf(exception)))
                        : latest.Fail(TaskAttemptEndReason.Error, Now), Now).RefreshReadiness())
                    : null, cancellationToken);
            return;
        }

        if (!started)
        {
            await MutateAsync(reference, current => current.FindTask(task.Id) is { Status: PlanTaskStatus.Running } latest
                ? new Change(current.WithTask(latest.Fail(TaskAttemptEndReason.Error, Now), Now).RefreshReadiness(),
                    Event(current, PlanEventKind.Failed, "The assignee cannot be used.", task.Id))
                : null, cancellationToken);
        }
    }

    private async Task VerifyAsync(WorkPlanRef reference, string taskId, CancellationToken cancellationToken)
    {
        if (_verifier is null
            || await ReadAsync(reference, cancellationToken) is not { } plan
            || plan.FindTask(taskId) is not { Status: PlanTaskStatus.Verifying, OpenAttempt: { } attempt } task
            || attempt is { Verdict: PlanVerdict.NeedsHuman, HumanDecision: null })
        {
            return;
        }

        var key = $"{plan.Id}/{taskId}/{attempt.Number}";
        PlanVerification result;
        try
        {
            result = await _verifier.VerifyTaskAsync(plan, task, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger?.LogWarning(exception, "Task {TaskId} of plan {PlanId} could not be checked.", taskId, plan.Id);
            result = new PlanVerification(PlanVerdict.Interrupted, []);
        }

        var verdict = result.Verdict;
        // A check that keeps failing goes to a person, never to done.
        if (verdict == PlanVerdict.Interrupted && _checkFailures.AddOrUpdate(key, 1, (_, n) => n + 1) >= 2) verdict = PlanVerdict.NeedsHuman;
        if (verdict != PlanVerdict.Interrupted) _checkFailures.TryRemove(key, out _);

        var applied = await MutateAsync(reference, current =>
        {
            if (current.FindTask(taskId) is not { Status: PlanTaskStatus.Verifying } latest || latest.OpenAttempt?.Number != attempt.Number) return null;
            var checkedTask = latest.AddCost(result.CostUsd).ApplyVerdict(verdict, result.Criteria, current.Limits.MaxAttemptsPerTask, Now);
            return new Change((current.WithTask(checkedTask, Now) with { SpentUsd = current.SpentUsd + result.CostUsd }).RefreshReadiness(),
                Event(current, PlanEventKind.TaskVerified, $"Checked: {verdict}.", taskId));
        }, cancellationToken);
        if (applied is null) await ChargeAsync(reference, result.CostUsd, cancellationToken);
    }

    // A check or a replan whose result no longer applies was still paid for.
    private async Task ChargeAsync(WorkPlanRef reference, decimal cost, CancellationToken cancellationToken)
    {
        if (cost > 0)
        {
            await MutateAsync(reference, current => new Change(current with { SpentUsd = current.SpentUsd + cost }), cancellationToken);
        }
    }

    private async Task ReplanFailedAsync(WorkPlanRef reference, CancellationToken cancellationToken)
    {
        if (await ReadAsync(reference, cancellationToken) is not { Status: WorkPlanStatus.Running } plan) return;
        var causes = plan.Tasks.Where(t => t.Status == PlanTaskStatus.Failed)
            .Select(t => new PlanReplanCause(
                t.Attempts.LastOrDefault()?.Verdict == PlanVerdict.Failed ? PlanReplanTrigger.VerdictFailed : PlanReplanTrigger.TaskFailed,
                string.Join("; ", t.Attempts.LastOrDefault()?.VerdictReasons.Where(r => !r.Passed).Select(r => r.Reason) ?? []), t.Id))
            .ToList();
        if (causes.Count > 0) await ReplanAsync(reference, plan, causes, cancellationToken);
    }

    /// <summary>Starts the event of a pause for a failed check of the whole plan; the reasons follow it.</summary>
    private const string FinalCheckFailed =
        "The result did not pass the final check. Resume accepts it as it is; cancel the plan to discard it.";

    private static string WorkOf(WorkPlan plan)
        => string.Join(';', plan.Tasks.Select(t => $"{t.Id}:{t.Status}:{t.Attempts.Count}"));

    private static Change PauseForCheck(WorkPlan plan, PlanPausedReason reason, PlanFinalCheck check, PlanEvent paused)
    {
        var detail = string.Join("; ", check.Failed.Select(c => $"{c.Criterion}: {c.Reason}"));
        return new Change(plan.Pause(reason, false, paused.At) with { FinalCheck = check },
            paused with { Summary = detail.Length == 0 ? FinalCheckFailed : Clip($"{FinalCheckFailed} {detail}") });
    }

    private async Task ReplanAsync(WorkPlanRef reference, WorkPlan plan, IReadOnlyList<PlanReplanCause> causes, CancellationToken cancellationToken,
        PlanFinalCheck? check = null)
    {
        if (_replanner is null || plan.ReplanCount >= plan.Limits.MaxReplans)
        {
            // Let the rest finish first.
            if (!plan.HasActiveTasks && !plan.Tasks.Any(t => t.Status == PlanTaskStatus.Ready))
            {
                await PauseAsync(reference, _replanner is null ? PlanPausedReason.NeedsInput : PlanPausedReason.ReplansExhausted, cancellationToken, check);
            }

            return;
        }

        PlanReplan replan;
        try
        {
            replan = await _replanner.ReplanAsync(plan, causes, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Never tried again on its own: the plan waits for a person instead of failing on every sweep.
            _logger?.LogError(exception, "Plan {PlanId} could not be replanned.", plan.Id);
            await MutateAsync(reference, current => current.Status is not (WorkPlanStatus.Running or WorkPlanStatus.Verifying)
                ? null
                : check is not null
                    ? PauseForCheck(current, PlanPausedReason.NeedsInput, check, Event(current, PlanEventKind.Paused, FinalCheckFailed))
                    : new Change(current.Pause(PlanPausedReason.NeedsInput, false, Now), Event(current, PlanEventKind.Paused,
                        "The planner could not be called to change the plan; a person has to decide.")), cancellationToken);
            return;
        }

        var applied = await MutateAsync(reference, current =>
        {
            if (current.Status is not (WorkPlanStatus.Running or WorkPlanStatus.Verifying) || current.ReplanCount != plan.ReplanCount) return null;
            var edit = PlanEditor.Apply(current, replan.Operations, Now);
            var next = edit.Plan with { ReplanCount = current.ReplanCount + 1, SpentUsd = current.SpentUsd + replan.CostUsd };
            if (!edit.Succeeded || replan.Operations.Count == 0)
            {
                if (check is not null)
                {
                    return PauseForCheck(next, PlanPausedReason.NeedsInput, check, Event(current, PlanEventKind.Paused, FinalCheckFailed));
                }

                return new Change(next.Pause(PlanPausedReason.NeedsInput, false, Now),
                    Event(current, PlanEventKind.Paused, "The plan could not be changed; a person has to decide."));
            }

            if (next.Status == WorkPlanStatus.Verifying) next = next.ReturnToRunning(Now);
            if (replan.RequiresApproval) next = next.RequireNewApproval(Now);
            return new Change(next, Event(current, PlanEventKind.Replanned, replan.Reason));
        }, cancellationToken);
        if (applied is null) await ChargeAsync(reference, replan.CostUsd, cancellationToken);
    }

    private Task<WorkPlan?> PauseAsync(WorkPlanRef reference, PlanPausedReason reason, CancellationToken cancellationToken,
        PlanFinalCheck? check = null)
        => MutateAsync(reference, plan => plan.Status is not (WorkPlanStatus.Running or WorkPlanStatus.Verifying)
            ? null
            : check is not null
                ? PauseForCheck(plan, reason, check, Event(plan, PlanEventKind.Paused, FinalCheckFailed))
                : new Change(plan.Pause(reason, false, Now), Event(plan, PlanEventKind.Paused, $"Paused: {reason}.")), cancellationToken);

    private async Task ReleaseAsync(WorkPlanRef reference, CancellationToken cancellationToken)
    {
        while (await ReadAsync(reference, cancellationToken) is { Status: WorkPlanStatus.Running } plan
               && plan.Tasks.Count(t => t.Status is PlanTaskStatus.Running or PlanTaskStatus.WaitingForInput) < plan.Limits.MaxParallelTasks
               && plan.RemainingUsd > 0)
        {
            var started = false;
            foreach (var task in plan.Tasks.Where(t => t.Status == PlanTaskStatus.Ready && t.Assignee.Kind != PlanAssigneeKind.Human
                         && (t.NotBefore is null || t.NotBefore <= Now)))
            {
                if (await TryReleaseAsync(reference, plan, task, cancellationToken))
                {
                    started = true;
                    break;
                }
            }

            if (!started) return;
        }
    }

    private async Task<bool> TryReleaseAsync(WorkPlanRef reference, WorkPlan plan, PlanTask task, CancellationToken cancellationToken)
    {
        IDistributedLockHandle? handle = null;
        var exclusive = task.ExclusiveResource is not null;
        if (exclusive) await _resources.WaitAsync(cancellationToken);
        try
        {
            if (exclusive)
            {
                if (_locks is not null)
                {
                    handle = await _locks.AcquireLockAsync($"plan_resource:{plan.TenantId}:{task.ExclusiveResource}", _options.LeaseDuration, cancellationToken);
                    if (handle is null) return false;
                }

                if (await ResourceBusyAsync(plan.TenantId, task.ExclusiveResource!, cancellationToken)) return false;
            }

            var runId = Guid.CreateVersion7();
            var earlier = task.Attempts.Skip(task.AttemptOffset).LastOrDefault()?.RunIds;
            var fork = task.ForkFrom;
            Guid? previous = fork?.RunId ?? (earlier is { Count: > 0 } ? earlier[^1] : null);
            var stored = await MutateAsync(reference, current =>
            {
                if (current.Status != WorkPlanStatus.Running || current.FindTask(task.Id) is not { Status: PlanTaskStatus.Ready } latest) return null;
                // A report belongs to the run that made it.
                return new Change(current.WithTask(latest.StartRun(runId, Now) with { Outputs = null }, Now),
                    Event(current, PlanEventKind.TaskStarted, $"Started: {latest.Title}.", latest.Id));
            }, cancellationToken);
            if (stored?.FindTask(task.Id) is not { } running) return false;
            await StartAsync(reference, stored, running, runId, previous, cancellationToken, fork?.Sequence);
            return true;
        }
        finally
        {
            if (handle is not null) await handle.DisposeAsync();
            if (exclusive) _resources.Release();
        }
    }

    private async Task<bool> ResourceBusyAsync(string tenantId, string resource, CancellationToken cancellationToken)
    {
        for (var offset = 0; ; offset += WorkPlanQuery.MaxLimit)
        {
            var page = await _store.ListAsync(new WorkPlanQuery(tenantId)
            {
                Statuses = [WorkPlanStatus.Running, WorkPlanStatus.Paused, WorkPlanStatus.AwaitingApproval],
                Offset = offset,
                Limit = WorkPlanQuery.MaxLimit
            }, cancellationToken);
            if (page.Any(p => p.Tasks.Any(t => t.ExclusiveResource == resource
                && t.Status is PlanTaskStatus.Running or PlanTaskStatus.WaitingForInput)))
            {
                return true;
            }

            if (page.Count < WorkPlanQuery.MaxLimit) return false;
        }
    }

    private async Task<string?> ApproverNameAsync(WorkPlan plan, CancellationToken cancellationToken)
    {
        if (_users is null || string.IsNullOrWhiteSpace(plan.ApprovedBy)) return null;
        var profile = (await _users.GetByIdAsync(plan.TenantId, plan.ApprovedBy, cancellationToken))?.Profile;
        return string.IsNullOrWhiteSpace(profile?.DisplayName) ? profile?.Email : profile.DisplayName;
    }

    private async Task FinishAsync(WorkPlanRef reference, CancellationToken cancellationToken)
    {
        // A person's pause lets the running tasks finish; when nothing is left after them there is nothing to hold back.
        await MutateAsync(reference, current => (current.Status == WorkPlanStatus.Running
                || current is { Status: WorkPlanStatus.Paused, PausedReason: PlanPausedReason.User })
            && current.Tasks.Count > 0
            && current.Tasks.All(t => PlanTransitions.IsSettled(t.Status))
                ? new Change(current.BeginVerification(Now))
                : null, cancellationToken);
        if (await ReadAsync(reference, cancellationToken) is not { Status: WorkPlanStatus.Verifying } plan) return;

        var approver = await ApproverNameAsync(plan, cancellationToken);

        // The person was told what did not pass and resumed: that is the decision, so the same work is not paid to be checked again.
        if (plan.FinalCheck is { } failed && failed.Work == WorkOf(plan))
        {
            await MutateAsync(reference, current => current.Status == WorkPlanStatus.Verifying
                ? new Change(current.Complete(PlanFinalReport.Build(current, Now, _options.ReportLanguage, approver), Now),
                    Event(current, PlanEventKind.Completed, "Completed."))
                : null, cancellationToken);
            return;
        }

        PlanVerification result;
        if (plan.Outcome is null) result = new PlanVerification(PlanVerdict.Satisfied, []);
        else if (_verifier is null) return;
        else result = await _verifier.VerifyPlanAsync(plan, cancellationToken);

        if (result.Verdict == PlanVerdict.Interrupted) return;
        var check = new PlanFinalCheck(WorkOf(plan), result.Criteria.Where(c => !c.Passed).ToList());
        var stored = await MutateAsync(reference, current =>
        {
            if (current.Status != WorkPlanStatus.Verifying) return null;
            var charged = current with { SpentUsd = current.SpentUsd + result.CostUsd };
            return result.Verdict switch
            {
                PlanVerdict.Satisfied => new Change(charged.Complete(PlanFinalReport.Build(charged, Now, _options.ReportLanguage, approver), Now),
                    Event(current, PlanEventKind.Completed, "Completed.")),
                PlanVerdict.NeedsHuman => PauseForCheck(charged, PlanPausedReason.NeedsInput, check,
                    Event(current, PlanEventKind.Paused, FinalCheckFailed)),
                _ => new Change(charged)
            };
        }, cancellationToken);
        if (stored is null) await ChargeAsync(reference, result.CostUsd, cancellationToken);

        // Still verifying: the outcome is not met.
        if (stored is { Status: WorkPlanStatus.Verifying })
        {
            var detail = string.Join("; ", result.Criteria.Where(c => !c.Passed).Select(c => c.Reason));
            if (_replanner is null || stored.ReplanCount >= stored.Limits.MaxReplans)
            {
                await PauseAsync(reference, _replanner is null ? PlanPausedReason.NeedsInput : PlanPausedReason.ReplansExhausted, cancellationToken, check);
            }
            else
            {
                await ReplanAsync(reference, stored, [new PlanReplanCause(PlanReplanTrigger.OutcomeNotMet, detail)], cancellationToken, check);
            }
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _resources.Dispose();
        base.Dispose();
    }
}
