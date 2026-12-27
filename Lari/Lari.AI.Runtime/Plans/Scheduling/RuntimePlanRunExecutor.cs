using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Plans.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.Shared.Concurrency;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Tools.Domain;
using Lari.AI.Runtime.Runs.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Plans.Scheduling;

/// <summary>
/// Runs a task through <see cref="IAgentRuntime"/>, under the run's own coordination lease and heartbeat. The request is built here
/// (and not rebuilt from a stored shell by the orchestrator) because continuing a run and capping its cost are request settings.
/// A run that pauses for a person is resumed by the host as any other run.
/// </summary>
public sealed class RuntimePlanRunExecutor : IPlanRunExecutor
{
    private const string LostReason = "The run was interrupted: the server executing it stopped before it finished.";

    private sealed class Local(RootRunBudget budget, decimal precharged)
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public decimal CostUsd => Math.Max(0, budget.CostUsd - precharged);
        public volatile bool Finished;
        public Exception? Failure;
    }

    private readonly IServiceProvider _services;
    private readonly PlanSchedulingOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<RuntimePlanRunExecutor>? _logger;
    private readonly ConcurrentDictionary<Guid, Local> _local = new();

    /// <summary>Creates the executor; the runtime and the stores are taken from the services.</summary>
    public RuntimePlanRunExecutor(IServiceProvider services, PlanSchedulingOptions options, TimeProvider? timeProvider = null,
        ILogger<RuntimePlanRunExecutor>? logger = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    private IRunStore Runs => _services.GetRequiredService<IRunStore>();

    private static Guid? AgentOf(WorkPlan plan, PlanTask task) => task.Assignee.Kind switch
    {
        PlanAssigneeKind.Agent => task.Assignee.AgentId,
        PlanAssigneeKind.Self => plan.RequestingAgentId ?? plan.PlannerAgentId,
        _ => null
    };

    // Continuing a run needs a parent: the run that asked for the plan, or a stable id of the task when there is none.
    private static AgentRunId ParentOf(WorkPlan plan, PlanTask task)
        => new(plan.RequestingRunId ?? new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(plan.Id + "/" + task.Id)).AsSpan(0, 16)));

    private async ValueTask<AgentDefinition?> AgentDefinitionAsync(WorkPlan plan, PlanTask task, CancellationToken cancellationToken)
        => AgentOf(plan, task) is { } id
            ? await _services.GetRequiredService<IAgentRegistry>().GetAsync(new AgentId(id), plan.TenantId, cancellationToken: cancellationToken)
            : null;

    /// <inheritdoc />
    public async ValueTask<bool> StartAsync(PlanRunStart start, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(start);
        var (plan, task) = (start.Plan, start.Task);
        if (await AgentDefinitionAsync(plan, task, cancellationToken) is not { } agent) return false;

        // The runtime has one cost ceiling for a run tree: what this run may not spend is charged in advance.
        var budget = new RootRunBudget();
        var precharged = 0m;
        if (_services.GetService<RuntimeLimits>()?.MaxRunCostUsd is { } ceiling && start.MaxCostUsd < ceiling)
        {
            precharged = ceiling - start.MaxCostUsd;
            budget.AddCost(precharged);
        }

        var advisorUses = await RemainingAdvisorUsesAsync(plan, task, start.RunId, cancellationToken);
        var request = new AgentRunRequest(agent.Id, start.Input)
        {
            RunId = start.RunId,
            TenantId = plan.TenantId,
            UserId = plan.OwnerUserId,
            InputPreviewSource = task.Title,
            PermissionCeiling = plan.PermissionCeiling,
            InputOrigin = plan.InputOrigin,
            ModelIdOverride = task.ModelOverride,
            ChatClientNameOverride = task.ModelOverride is null ? null : agent.ChatClientName,
            ReasoningEffortOverride = task.Effort,
            ParentRunId = ParentOf(plan, task),
            ContinuesRunId = start.ContinuesRunId is { } previous ? new AgentRunId(previous) : null,
            ContinuesFromSequence = start.ContinuesFromSequence,
            RetainTranscript = true,
            AllowsUserQuestions = true,
            BrandId = plan.BrandId,
            RootBudget = budget,
            AdvisorModel = advisorUses > 0 ? plan.Limits.AdvisorModel : null,
            AdvisorMaxUses = advisorUses > 0 ? advisorUses : null
        };
        var local = new Local(budget, precharged);
        _local[start.RunId] = local;
        var attempt = task.OpenAttempt?.Number ?? task.Attempts.Count;
        _ = Task.Run(() => ExecuteAsync(request, local, plan.Id, task.Id, attempt), CancellationToken.None);
        return true;
    }

    private async Task ExecuteAsync(AgentRunRequest request, Local local, string planId, string taskId, int attempt)
    {
        var runId = new AgentRunId(request.RunId!.Value);
        using var activity = LariDiagnostics.ActivitySource.StartActivity("lari.plan.task");
        activity?.SetTag(PlanRunLabels.PlanId, planId);
        activity?.SetTag(PlanRunLabels.TaskId, taskId);
        activity?.SetTag(PlanRunLabels.Attempt, attempt);
        IDistributedLockHandle? handle = null;
        using var finished = new CancellationTokenSource();
        Task? beat = null;
        try
        {
            if (_services.GetService<IDistributedLockService>() is { } locks)
            {
                handle = await locks.AcquireLockAsync($"run_lock:{runId.Value}", _options.LostRunAfter);
                if (handle is null) return;
            }

            beat = HeartbeatAsync(runId, handle, local, finished.Token);
            await foreach (var _ in _services.GetRequiredService<IAgentRuntime>().RunAsync(request, local.Cancellation.Token))
            {
                // The runtime stores and publishes the events.
            }
        }
        catch (Exception exception)
        {
            local.Failure = exception;
            _logger?.LogWarning("Run {RunId} of plan {PlanId} ended with {ExceptionType}.", runId.Value, planId, exception.GetType().Name);
        }
        finally
        {
            await finished.CancelAsync();
            if (beat is not null) await beat;
            if (handle is not null) await handle.DisposeAsync();
            if (_services.GetService<IRunCancellationStore>() is { } cancellations)
            {
                await cancellations.ClearAsync(runId, CancellationToken.None);
            }

            local.Finished = true;
        }
    }

    private async Task HeartbeatAsync(AgentRunId runId, IDistributedLockHandle? handle, Local local, CancellationToken stop)
    {
        var last = _time.GetUtcNow();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                // Short steps, so a cancellation asked on another node is seen quickly.
                await Task.Delay(TimeSpan.FromSeconds(2), _time, stop);
                if (_services.GetService<IRunCancellationStore>() is { } cancellations
                    && await cancellations.IsCancellationRequestedAsync(runId, stop))
                {
                    await local.Cancellation.CancelAsync();
                }

                if (_time.GetUtcNow() - last < _options.HeartbeatInterval) continue;
                last = _time.GetUtcNow();
                if ((handle is not null && !await handle.RenewAsync(stop))
                    || !await Runs.TryRecordHeartbeatAsync(runId, last, handle?.FencingToken ?? 0, stop))
                {
                    await local.Cancellation.CancelAsync();
                    return;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger?.LogWarning("Heartbeat of run {RunId} failed: {ExceptionType}.", runId.Value, exception.GetType().Name);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<PlanRunSnapshot> ObserveAsync(WorkPlan plan, PlanTask task, Guid runId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(task);
        var id = new AgentRunId(runId);
        _local.TryGetValue(runId, out var local);
        var executing = local is { Finished: false };
        var run = await Runs.GetAsync(id, plan.TenantId, cancellationToken);
        if (run is null)
        {
            if (executing) return new PlanRunSnapshot(PlanRunState.Running);
            if (local?.Failure is not { } thrown)
            {
                return new PlanRunSnapshot(PlanRunState.Lost) { Error = "The run never started.", Retryable = true };
            }

            var known = thrown as LariException;
            return new PlanRunSnapshot(PlanRunState.Failed)
            {
                Error = thrown.GetType().Name,
                Retryable = known?.IsRetryable ?? false,
                RetryAfter = ModelCallRetryPolicy.RetryAfterOf(thrown),
                BudgetExceeded = known?.Category == LariErrorCategory.BudgetExceeded
            };
        }

        IReadOnlyList<AgentRunEvent> events = _services.GetService<IAgentRunEventStore>() is { } store
            ? await store.GetByRunAsync(plan.TenantId, id, 0, cancellationToken)
            : [];
        var own = events.Where(e => e.RunId == id).ToList();
        var lastEvent = events.Count == 0 ? (DateTimeOffset?)null : events.Max(e => e.Timestamp);
        var snapshot = new PlanRunSnapshot(PlanRunState.Running)
        {
            LastActivity = lastEvent ?? run.StartedAt ?? run.CreatedAt,
            // The events count what this process did not see (a lost run, or one resumed on another node).
            CostUsd = Math.Max(local?.CostUsd ?? 0, CostOf(events))
        };

        if (run.State is AgentRunState.WaitingForApproval or AgentRunState.WaitingForInput)
        {
            return snapshot with { State = PlanRunState.Waiting };
        }

        if (!AgentRunTransitions.IsTerminal(run.State))
        {
            var seen = new[] { run.LastHeartbeatAt, lastEvent, run.CreatedAt }.Max()!.Value;
            if (executing || _time.GetUtcNow() - seen < _options.LostRunAfter || IsExecutingHere(id)) return snapshot;
            await EndLostRunAsync(run, cancellationToken);
            return snapshot with { State = PlanRunState.Lost, Error = "The server executing the run stopped.", Retryable = true };
        }

        var answer = own.LastOrDefault(e => e.Type == AgentRunEventType.RunCompleted)?.Data;
        // Abandoned-run recovery ends a run with a retryable error of kind "abandoned".
        var failure = own.LastOrDefault(e => e.Error is not null)?.Error;
        return snapshot with
        {
            State = run.State switch
            {
                AgentRunState.Completed => PlanRunState.Completed,
                AgentRunState.Capped or AgentRunState.TimedOut => PlanRunState.Capped,
                AgentRunState.Cancelled => PlanRunState.Cancelled,
                _ => PlanRunState.Failed
            },
            Output = Read(answer, "output"),
            CappedBy = run.State == AgentRunState.TimedOut ? "duration" : Read(answer, "cappedBy") ?? Read(answer, "reason") ?? "limit",
            Error = run.ErrorMessage,
            Retryable = failure?.Retryable ?? run.ErrorMessage == LostReason,
            RetryAfter = failure?.RetryAfter,
            BudgetExceeded = own.Any(e => e.Type == AgentRunEventType.BudgetExceeded),
            Effects = await EffectsAsync(plan, task, runId, own, cancellationToken)
        };
    }

    // Nothing else ends the record of a lost run on a single node: it would show as running for ever. The run's lease is the
    // authority, so a run whose lease somebody holds is left alone.
    private async Task EndLostRunAsync(AgentRun run, CancellationToken cancellationToken)
    {
        IDistributedLockHandle? handle = null;
        try
        {
            if (_services.GetService<IDistributedLockService>() is { } locks)
            {
                handle = await locks.AcquireLockAsync($"run_lock:{run.Id.Value}", _options.LostRunAfter, cancellationToken);
                if (handle is null) return;
            }

            var current = await Runs.GetAsync(run.Id, run.TenantId, cancellationToken);
            if (current is null || AgentRunTransitions.IsTerminal(current.State)) return;

            var token = handle?.FencingToken ?? RunFencing.Unfenced;
            var bus = _services.GetService<IRunEventBus>();
            if (bus is not null && !await bus.FenceAsync(run.Id, token, cancellationToken)) return;
            var now = _time.GetUtcNow();
            if (!await Runs.CompleteAsync(new RunCompletion(run.Id, AgentRunState.Failed, now, LostReason), token, cancellationToken)
                || bus is null)
            {
                return;
            }

            await bus.PublishAsync(
                new AgentRunEvent(AgentRunEventType.RunFailed, LostReason, now)
                {
                    RunId = run.Id,
                    TenantId = run.TenantId,
                    SessionId = run.SessionId,
                    Sequence = await bus.GetLastSequenceAsync(run.Id, cancellationToken) + 1,
                    Error = new AgentRunError("abandoned", Retryable: true)
                },
                token,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The plan goes on either way: the task is retried with a new run.
            _logger?.LogWarning("Lost run {RunId} could not be ended: {ExceptionType}.", run.Id.Value, exception.GetType().Name);
        }
        finally
        {
            if (handle is not null) await handle.DisposeAsync();
        }
    }

    private static decimal CostOf(IReadOnlyList<AgentRunEvent> events)
    {
        var total = 0m;
        foreach (var runEvent in events)
        {
            if (runEvent.Type != AgentRunEventType.UsageRecorded) continue;
            if (UsageOf(runEvent) is { EstimatedCost: { } cost } usage && string.Equals(usage.Currency ?? "USD", "USD", StringComparison.OrdinalIgnoreCase))
            {
                total += cost;
            }
        }

        return total;
    }

    private bool IsExecutingHere(AgentRunId runId)
    {
        if (_services.GetService<IAgentRunOrchestrator>() is not ILocalRunExecution execution) return false;
        using var idle = execution.TryHoldIdleRun(runId);
        return idle is null;
    }

    private static JsonElement Element(object data) => data is JsonElement json ? json : JsonSerializer.SerializeToElement(data);

    private static string? Read(object? data, string property)
    {
        if (data is null) return null;
        var element = Element(data);
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private async ValueTask<IReadOnlyList<PlanTaskEffect>> EffectsAsync(
        WorkPlan plan, PlanTask task, Guid runId, IReadOnlyList<AgentRunEvent> events, CancellationToken cancellationToken)
    {
        var completed = events.Where(e => e.Type == AgentRunEventType.ToolCallCompleted && e.Data is not null).ToList();
        if (completed.Count == 0) return [];
        var agent = await AgentDefinitionAsync(plan, task, cancellationToken);
        var writes = (agent?.Tools ?? [])
            .Where(t => t.Risk != ToolRisk.ReadOnly || t.RequiresApproval)
            .Select(t => t.Name)
            .ToHashSet(StringComparer.Ordinal);
        var effects = new List<PlanTaskEffect>();
        foreach (var runEvent in completed)
        {
            var element = Element(runEvent.Data!);
            if (Read(element, "toolName") is not { } tool || !writes.Contains(tool)
                || (element.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True))
            {
                continue;
            }

            effects.Add(new PlanTaskEffect(tool, Read(element, "annotationText") ?? tool, runId, runEvent.Timestamp));
        }

        return effects;
    }

    /// <inheritdoc />
    public async ValueTask<bool> CanContinueAsync(WorkPlan plan, PlanTask task, Guid previousRunId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(task);
        var previous = await Runs.GetAsync(new AgentRunId(previousRunId), plan.TenantId, cancellationToken);
        // A transcript with consultations cannot go on without the advisor tool: once the task's are used up, the next run is fresh.
        if (plan.Limits.AdvisorModel is not null && await RemainingAdvisorUsesAsync(plan, task, Guid.Empty, cancellationToken) == 0) return false;
        // About four characters to a token.
        return previous is not null
            && AgentRunTransitions.IsTerminal(previous.State)
            && previous.AgentId.Value == AgentOf(plan, task)
            && previous.ParentRunId == ParentOf(plan, task)
            && previous.UserId == plan.OwnerUserId
            && previous.ToolCallCheckpoint?.TranscriptJson is { } transcript
            && transcript.Length / 4 < _options.ContextWindowTokens * _options.MaxContinuedContextRatio;
    }

    // Consultations left to the task, from what its earlier runs recorded; 0 without an advisor, and while an earlier run has not
    // ended (waiting or lost): what it may still consult is not known.
    private async ValueTask<int> RemainingAdvisorUsesAsync(WorkPlan plan, PlanTask task, Guid starting, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(plan.Limits.AdvisorModel)) return 0;
        var left = plan.Limits.AdvisorMaxUsesPerTask;
        if (_services.GetService<IAgentRunEventStore>() is not { } store) return left;
        foreach (var runId in task.Attempts.SelectMany(a => a.RunIds).Distinct().Where(id => id != starting))
        {
            if (_local.TryGetValue(runId, out var local) && !local.Finished) return 0;
            if (await Runs.GetAsync(new AgentRunId(runId), plan.TenantId, cancellationToken) is { } run && !AgentRunTransitions.IsTerminal(run.State)) return 0;
            foreach (var runEvent in await store.GetByRunAsync(plan.TenantId, new AgentRunId(runId), 0, cancellationToken))
            {
                if (runEvent.Type == AgentRunEventType.UsageRecorded && runEvent.RunId.Value == runId) left -= UsageOf(runEvent)?.AdvisorCalls ?? 0;
            }
        }

        return Math.Max(0, left);
    }

    private static LariUsageRecorded? UsageOf(AgentRunEvent runEvent)
        => runEvent.Data as LariUsageRecorded
            ?? (runEvent.Data is JsonElement { ValueKind: JsonValueKind.Object } json ? json.Deserialize<LariUsageRecorded>(JsonSerializerOptions.Web) : null);

    /// <inheritdoc />
    public async ValueTask CancelAsync(string tenantId, Guid runId, CancellationToken cancellationToken = default)
    {
        var id = new AgentRunId(runId);
        var run = await Runs.GetAsync(id, tenantId, cancellationToken);
        if (run is not null && AgentRunTransitions.IsTerminal(run.State)) return;
        if (run is not null && AgentRunTransitions.IsPaused(run.State))
        {
            try
            {
                await _services.GetRequiredService<IAgentRuntime>().CancelWaitingRunAsync(id, tenantId, cancellationToken);
            }
            catch (InvalidOperationException)
            {
                // A decision claimed the run first; the flag below stops it.
            }
        }

        if (_local.TryGetValue(runId, out var local) && !local.Finished) await local.Cancellation.CancelAsync();
        if (_services.GetService<IRunCancellationStore>() is { } cancellations)
        {
            await cancellations.RequestCancellationAsync(id, cancellationToken);
        }
    }
}
