using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Voice.Domain;

namespace Lari.AI.Core.Plans.Domain;

/// <summary>
/// A long piece of work split into tasks. Immutable: every change is a new value written with a compare-and-set on
/// <see cref="Version"/> (<c>IWorkPlanStore.TryUpdateAsync</c>). Status moves go through the methods, which refuse an illegal one.
/// </summary>
/// <param name="Id">The plan id.</param>
/// <param name="TenantId">The owning tenant; every store call is scoped by it.</param>
/// <param name="OwnerUserId">The plan acts as this user.</param>
/// <param name="Title">The name a person reads.</param>
/// <param name="Goal">What the plan has to achieve.</param>
/// <param name="PlannerAgentId">The agent that writes and changes the tasks.</param>
/// <param name="CreatedAt">When it was created (UTC).</param>
public sealed record WorkPlan(
    string Id,
    string TenantId,
    string OwnerUserId,
    string Title,
    string Goal,
    Guid PlannerAgentId,
    DateTimeOffset CreatedAt)
{
    /// <summary>The chat session it was asked in.</summary>
    public string? SessionId { get; init; }
    /// <summary>The agent that asked for the plan; the <see cref="PlanAssigneeKind.Self"/> assignee.</summary>
    public Guid? RequestingAgentId { get; init; }
    /// <summary>The run that asked for the plan.</summary>
    public Guid? RequestingRunId { get; init; }
    /// <summary>The brand the host pinned the request to; every task run is pinned to it. <c>null</c>: none.</summary>
    public string? BrandId { get; init; }
    /// <summary>The state.</summary>
    public WorkPlanStatus Status { get; init; }
    /// <summary>Optimistic concurrency token. A store sets 1 on create and adds 1 on every accepted update.</summary>
    public long Version { get; init; }
    /// <summary>The limits.</summary>
    public PlanLimits Limits { get; init; } = new();
    /// <summary>The approval mode that applied when the plan was created.</summary>
    public PlanApprovalMode ApprovalMode { get; init; }
    /// <summary>Who approved it.</summary>
    public string? ApprovedBy { get; init; }
    /// <summary>When it was approved.</summary>
    public DateTimeOffset? ApprovedAt { get; init; }
    /// <summary>The version the approver saw.</summary>
    public long? ApprovedVersion { get; init; }
    /// <summary>The estimated cost at approval, to detect a replan that needs a new one.</summary>
    public decimal? ApprovedEstimateUsd { get; init; }
    /// <summary>The rubric of the whole plan, checked at the end.</summary>
    public AgentOutcome? Outcome { get; init; }
    /// <summary>The tasks.</summary>
    public IReadOnlyList<PlanTask> Tasks { get; init; } = [];
    /// <summary>Times the planner changed the plan.</summary>
    public int ReplanCount { get; init; }
    /// <summary>What was spent, in USD.</summary>
    public decimal SpentUsd { get; init; }
    /// <summary>The estimated cost, in USD.</summary>
    public decimal EstimatedUsd { get; init; }
    /// <summary>Why it is paused.</summary>
    public PlanPausedReason? PausedReason { get; init; }
    /// <summary>Set when the scheduler has to stop the runs going on (pause now, cancel, failure).</summary>
    public bool StopRunningRequested { get; init; }
    /// <summary>The reason of a failure, rejection or cancellation.</summary>
    public string? StatusReason { get; init; }
    /// <summary>The validation problems of a draft.</summary>
    public IReadOnlyList<PlanProblem> Problems { get; init; } = [];
    /// <summary>The permission ceiling of the key that created the plan; every task run gets it.</summary>
    public IReadOnlyList<string>? PermissionCeiling { get; init; }
    /// <summary>How the request for the plan arrived; every task run gets it, so a plan asked by audio stays so.</summary>
    public InputOrigin InputOrigin { get; init; } = InputOrigin.Typed;
    /// <summary>When it was last changed.</summary>
    public DateTimeOffset UpdatedAt { get; init; } = CreatedAt;
    /// <summary>When it first started running.</summary>
    public DateTimeOffset? StartedAt { get; init; }
    /// <summary>When it reached a final state.</summary>
    public DateTimeOffset? FinishedAt { get; init; }
    /// <summary>The final report: what was done, outputs, cost, time, attempts, who approved.</summary>
    public string? FinalReport { get; init; }
    /// <summary>The failed check of the whole plan that is waiting for a person.</summary>
    public PlanFinalCheck? FinalCheck { get; init; }

    /// <summary>A new plan id.</summary>
    public static string NewId() => "plan_" + Guid.CreateVersion7().ToString("N");

    /// <summary>Whether the plan reached a final state.</summary>
    public bool IsTerminal => PlanTransitions.IsTerminal(Status);

    /// <summary>Whether a task may have a run going on.</summary>
    public bool HasActiveTasks => Tasks.Any(t => PlanTransitions.IsActive(t.Status));

    /// <summary>
    /// Whether the scheduler has work: running or verifying, runs to stop, or a paused or re-approval plan whose tasks are still finishing.
    /// </summary>
    public bool NeedsScheduling
        => Status is WorkPlanStatus.Running or WorkPlanStatus.Verifying || StopRunningRequested || (!IsTerminal && HasActiveTasks);

    /// <summary>What is left of the cost limit, never negative.</summary>
    public decimal RemainingUsd => Math.Max(0, Limits.MaxPlanCostUsd - SpentUsd);

    /// <summary>The task with this id, or <c>null</c>.</summary>
    public PlanTask? FindTask(string taskId) => Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));

    /// <summary>The plan with one task replaced (by id). Does not recompute readiness; see <see cref="RefreshReadiness"/>.</summary>
    public WorkPlan WithTask(PlanTask task, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (FindTask(task.Id) is null) throw new PlanRuleException("unknown_task", $"The plan has no task {task.Id}.");
        return this with { Tasks = [.. Tasks.Select(t => t.Id == task.Id ? task : t)], UpdatedAt = now };
    }

    /// <summary>
    /// Moves waiting tasks by their dependencies: pending to ready when all are done or skipped, to blocked when one failed, was cancelled
    /// or is blocked, and back again when that is resolved.
    /// </summary>
    public WorkPlan RefreshReadiness()
    {
        var tasks = Tasks.ToDictionary(t => t.Id, StringComparer.Ordinal);
        bool changed;
        do
        {
            changed = false;
            foreach (var id in Tasks.Select(t => t.Id))
            {
                var task = tasks[id];
                var deps = task.DependsOn.Select(d => tasks.TryGetValue(d, out var dep) ? dep.Status : PlanTaskStatus.Pending).ToList();
                var broken = deps.Any(s => s is PlanTaskStatus.Failed or PlanTaskStatus.Cancelled or PlanTaskStatus.Blocked);
                var settled = deps.All(PlanTransitions.IsSettled);
                var next = task.Status switch
                {
                    PlanTaskStatus.Pending when broken => task.Block(),
                    PlanTaskStatus.Pending when settled => task.MakeReady(),
                    PlanTaskStatus.Ready when broken => task.Block(),
                    PlanTaskStatus.Ready when !settled => task.ReturnToPending(),
                    PlanTaskStatus.Blocked when !broken => task.Unblock(),
                    _ => task
                };
                if (!ReferenceEquals(next, task))
                {
                    tasks[id] = next;
                    changed = true;
                }
            }
        }
        while (changed);

        return this with { Tasks = [.. Tasks.Select(t => tasks[t.Id])] };
    }

    private WorkPlan MoveTo(WorkPlanStatus to, DateTimeOffset now)
        => PlanTransitions.CanTransition(Status, to)
            ? this with
            {
                Status = to,
                UpdatedAt = now,
                PausedReason = null,
                FinishedAt = PlanTransitions.IsTerminal(to) ? now : null
            }
            : throw PlanRuleException.Transition($"Plan {Id}", Status, to);

    private void Require(WorkPlanStatus to, params WorkPlanStatus[] from)
    {
        if (!from.Contains(Status)) throw PlanRuleException.Transition($"Plan {Id}", Status, to);
    }

    private WorkPlan Start(DateTimeOffset now) => MoveTo(WorkPlanStatus.Running, now).RefreshReadiness() with { StartedAt = StartedAt ?? now };

    /// <summary>A valid draft is submitted: it waits for approval, or starts.</summary>
    public WorkPlan Submit(bool requiresApproval, DateTimeOffset now)
    {
        Require(requiresApproval ? WorkPlanStatus.AwaitingApproval : WorkPlanStatus.Running, WorkPlanStatus.Drafting, WorkPlanStatus.Draft);
        // What a person rejected it for belongs to the draft they saw, not to the plan sent again.
        var clean = this with { Problems = [], StatusReason = null };
        return requiresApproval ? clean.MoveTo(WorkPlanStatus.AwaitingApproval, now) : clean.Start(now);
    }

    /// <summary>The draft could not be made valid.</summary>
    public WorkPlan MarkDraft(IReadOnlyList<PlanProblem> problems, DateTimeOffset now)
    {
        Require(WorkPlanStatus.Draft, WorkPlanStatus.Drafting);
        return MoveTo(WorkPlanStatus.Draft, now) with { Problems = problems };
    }

    /// <summary>A person approves the plan it saw: <paramref name="seenVersion"/> must be the current one.</summary>
    public WorkPlan Approve(string userId, long seenVersion, DateTimeOffset now)
    {
        Require(WorkPlanStatus.Running, WorkPlanStatus.AwaitingApproval);
        if (seenVersion != Version) throw new PlanRuleException("version_conflict", "The plan changed since it was reviewed.");
        return Start(now) with { ApprovedBy = userId, ApprovedAt = now, ApprovedVersion = seenVersion, ApprovedEstimateUsd = EstimatedUsd };
    }

    /// <summary>A person rejects the plan; it goes back to draft.</summary>
    public WorkPlan Reject(string reason, DateTimeOffset now)
    {
        Require(WorkPlanStatus.Draft, WorkPlanStatus.AwaitingApproval);
        return MoveTo(WorkPlanStatus.Draft, now) with { StatusReason = reason };
    }

    /// <summary>A change needs a new approval.</summary>
    public WorkPlan RequireNewApproval(DateTimeOffset now)
    {
        Require(WorkPlanStatus.AwaitingApproval, WorkPlanStatus.Running, WorkPlanStatus.Paused, WorkPlanStatus.Verifying);
        return MoveTo(WorkPlanStatus.AwaitingApproval, now);
    }

    /// <summary>Pauses. Without <paramref name="stopRunning"/> the running tasks finish; with it the scheduler stops them at once.</summary>
    public WorkPlan Pause(PlanPausedReason reason, bool stopRunning, DateTimeOffset now)
        => MoveTo(WorkPlanStatus.Paused, now) with { PausedReason = reason, StopRunningRequested = stopRunning && HasActiveTasks };

    /// <summary>Resumes a paused plan.</summary>
    public WorkPlan Resume(DateTimeOffset now)
    {
        Require(WorkPlanStatus.Running, WorkPlanStatus.Paused);
        return Start(now) with { StopRunningRequested = false };
    }

    /// <summary>Every task is done or skipped: the whole plan is checked.</summary>
    public WorkPlan BeginVerification(DateTimeOffset now)
    {
        Require(WorkPlanStatus.Verifying, WorkPlanStatus.Running, WorkPlanStatus.Paused);
        return Tasks.All(t => PlanTransitions.IsSettled(t.Status))
            ? MoveTo(WorkPlanStatus.Verifying, now)
            : throw new PlanRuleException("tasks_not_settled", "Some tasks are not done or skipped.");
    }

    /// <summary>The check of the whole plan failed: back to running after a replan.</summary>
    public WorkPlan ReturnToRunning(DateTimeOffset now)
    {
        Require(WorkPlanStatus.Running, WorkPlanStatus.Verifying);
        return Start(now);
    }

    /// <summary>The plan is finished.</summary>
    public WorkPlan Complete(string finalReport, DateTimeOffset now) => MoveTo(WorkPlanStatus.Completed, now) with { FinalReport = finalReport };

    /// <summary>The plan gives up; unfinished tasks are cancelled.</summary>
    public WorkPlan Fail(string reason, DateTimeOffset now) => End(WorkPlanStatus.Failed, reason, now);

    /// <summary>A person cancels the plan; unfinished tasks are cancelled and their runs stopped.</summary>
    public WorkPlan Cancel(string reason, DateTimeOffset now) => End(WorkPlanStatus.Cancelled, reason, now);

    private WorkPlan End(WorkPlanStatus to, string reason, DateTimeOffset now)
    {
        var stop = HasActiveTasks;
        return MoveTo(to, now) with
        {
            StatusReason = reason,
            StopRunningRequested = stop,
            Tasks = [.. Tasks.Select(t => PlanTransitions.CanTransition(t.Status, PlanTaskStatus.Cancelled) ? t.Cancel(now) : t)]
        };
    }

    /// <summary>The scheduler stopped the runs it was asked to stop.</summary>
    public WorkPlan StopHandled(DateTimeOffset now) => this with { StopRunningRequested = false, UpdatedAt = now };
}

/// <summary>A check of the whole plan that did not pass and paused it. Resuming with the same work accepts the result.</summary>
/// <param name="Work">The tasks and attempts that were checked, so changed work is checked again.</param>
/// <param name="Failed">What did not pass.</param>
public sealed record PlanFinalCheck(string Work, IReadOnlyList<CriterionVerdict> Failed);
