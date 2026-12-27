using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Plans.Domain;

/// <summary>The kind of one change to the tasks of a plan.</summary>
public enum PlanOperationKind
{
    /// <summary>Add <see cref="PlanOperation.Task"/>.</summary>
    AddTask,
    /// <summary>Change the text, criteria, cost or model of a task with the non-null fields of the operation.</summary>
    EditTask,
    /// <summary>Replace a task with <see cref="PlanOperation.Subtasks"/>; its dependents wait for all of them.</summary>
    SplitTask,
    /// <summary>Give a task to <see cref="PlanOperation.Assignee"/>.</summary>
    Reassign,
    /// <summary>Leave a task out, with <see cref="PlanOperation.Reason"/>.</summary>
    SkipTask,
    /// <summary>Replace the dependencies of a task with <see cref="PlanOperation.DependsOn"/>.</summary>
    SetDependencies,
    /// <summary>Change the limits of the plan. Only a person may.</summary>
    SetLimits
}

/// <summary>One change, used by the planner, the replan tool and the web API alike.</summary>
/// <param name="Kind">What to change.</param>
/// <param name="TaskId">The task, except for add and set-limits.</param>
public sealed record PlanOperation(PlanOperationKind Kind, string? TaskId = null)
{
    /// <summary>The task to add.</summary>
    public PlanTask? Task { get; init; }
    /// <summary>The tasks that replace a split one.</summary>
    public IReadOnlyList<PlanTask>? Subtasks { get; init; }
    /// <summary>New title.</summary>
    public string? Title { get; init; }
    /// <summary>New instructions.</summary>
    public string? Instructions { get; init; }
    /// <summary>New done criteria.</summary>
    public IReadOnlyList<DoneCheck>? DoneWhen { get; init; }
    /// <summary>New model override.</summary>
    public string? ModelOverride { get; init; }
    /// <summary>New reasoning effort.</summary>
    public ReasoningEffort? Effort { get; init; }
    /// <summary>New cost estimate.</summary>
    public decimal? EstimatedUsd { get; init; }
    /// <summary>New assignee.</summary>
    public PlanAssignee? Assignee { get; init; }
    /// <summary>New dependencies.</summary>
    public IReadOnlyList<string>? DependsOn { get; init; }
    /// <summary>Why the task is skipped.</summary>
    public string? Reason { get; init; }
    /// <summary>New limits.</summary>
    public PlanLimits? Limits { get; init; }
}

/// <summary>The result of <see cref="PlanEditor.Apply"/>.</summary>
/// <param name="Plan">The changed plan, or the original when there are problems.</param>
/// <param name="Problems">Why nothing was changed.</param>
/// <param name="ChangedTaskIds">The tasks that were added or changed by the operations.</param>
public sealed record PlanEditResult(WorkPlan Plan, IReadOnlyList<PlanProblem> Problems, IReadOnlyList<string> ChangedTaskIds)
{
    /// <summary>Whether the change was applied.</summary>
    public bool Succeeded => Problems.Count == 0;
}

/// <summary>Applies changes to the unfinished part of a plan, all or nothing.</summary>
public static class PlanEditor
{
    /// <summary>
    /// Applies <paramref name="operations"/>, validates the result and recomputes readiness. A running, done, skipped or cancelled
    /// task is never touched. A changed task starts again with a fresh attempt budget. The stored version is not changed: write the
    /// result with a compare-and-set on the version that was read.
    /// </summary>
    public static PlanEditResult Apply(
        WorkPlan plan, IReadOnlyList<PlanOperation> operations, DateTimeOffset now,
        PlanValidationContext? context = null, bool allowLimits = false)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(operations);
        if (plan.IsTerminal) return Refused(plan, new("plan_finished", "The plan is finished."));

        var next = plan;
        var changed = new List<string>();
        foreach (var operation in operations)
        {
            try
            {
                next = ApplyOne(next, operation, now, allowLimits, changed);
            }
            catch (PlanRuleException refused)
            {
                return Refused(plan, new(refused.Code, refused.Message, operation.TaskId));
            }
        }

        var problems = PlanValidator.Validate(next, context);
        if (problems.Count > 0) return new PlanEditResult(plan, problems, []);

        next = next with { EstimatedUsd = next.Tasks.Where(t => t.Status != PlanTaskStatus.Skipped).Sum(t => t.EstimatedUsd), UpdatedAt = now };
        return new PlanEditResult(next.RefreshReadiness(), [], changed.Distinct(StringComparer.Ordinal).ToList());
    }

    private static PlanEditResult Refused(WorkPlan plan, PlanProblem problem) => new(plan, [problem], []);

    private static WorkPlan ApplyOne(WorkPlan plan, PlanOperation operation, DateTimeOffset now, bool allowLimits, List<string> changed)
    {
        if (operation.Kind == PlanOperationKind.SetLimits)
        {
            if (!allowLimits) throw new PlanRuleException("limits_not_allowed", "Only a person changes the limits.");
            return plan with { Limits = operation.Limits ?? throw Missing("limits") };
        }

        if (operation.Kind == PlanOperationKind.AddTask)
        {
            var added = Fresh(operation.Task ?? throw Missing("task"), null);
            if (plan.FindTask(added.Id) is not null) throw new PlanRuleException("duplicate_id", $"The plan already has a task {added.Id}.");
            changed.Add(added.Id);
            return plan with { Tasks = [.. plan.Tasks, added] };
        }

        var task = plan.FindTask(operation.TaskId ?? throw Missing("task id"))
            ?? throw new PlanRuleException("unknown_task", $"The plan has no task {operation.TaskId}.");
        if (!PlanTransitions.IsEditable(task.Status))
        {
            throw new PlanRuleException("task_not_editable", $"Task {task.Id} is {task.Status} and cannot be changed.");
        }

        changed.Add(task.Id);
        switch (operation.Kind)
        {
            case PlanOperationKind.EditTask:
                return plan.WithTask((task with
                {
                    Title = operation.Title ?? task.Title,
                    Instructions = operation.Instructions ?? task.Instructions,
                    DoneWhen = operation.DoneWhen ?? task.DoneWhen,
                    ModelOverride = operation.ModelOverride ?? task.ModelOverride,
                    Effort = operation.Effort ?? task.Effort,
                    EstimatedUsd = operation.EstimatedUsd ?? task.EstimatedUsd
                }).Retry(now), now);
            case PlanOperationKind.Reassign:
                return plan.WithTask((task with { Assignee = operation.Assignee ?? throw Missing("assignee") }).Retry(now), now);
            case PlanOperationKind.SetDependencies:
                return plan.WithTask((task with { DependsOn = operation.DependsOn ?? throw Missing("dependencies") }).Retry(now), now);
            case PlanOperationKind.SkipTask:
                return plan.WithTask(task.Skip(operation.Reason ?? string.Empty, now), now);
            case PlanOperationKind.SplitTask:
                if (operation.Subtasks is not { Count: > 0 } subtasks) throw Missing("subtasks");
                var parts = subtasks.Select(s => Fresh(s, task.Id)).ToList();
                var ids = parts.Select(p => p.Id).ToList();
                if (ids.Any(id => plan.FindTask(id) is not null)) throw new PlanRuleException("duplicate_id", "A subtask id is already used.");
                changed.AddRange(ids);
                var skipped = task.Skip("Split into smaller tasks.", now);
                return plan with
                {
                    Tasks =
                    [
                        .. plan.Tasks.Select(t => t.Id == task.Id ? skipped
                            : t.DependsOn.Contains(task.Id) ? t with { DependsOn = [.. t.DependsOn.Where(d => d != task.Id), .. ids] }
                            : t),
                        // A part without dependencies of its own inherits those of the split task.
                        .. parts.Select(p => p.DependsOn.Count == 0 ? p with { DependsOn = task.DependsOn } : p)
                    ]
                };
            default:
                throw new PlanRuleException("unknown_operation", "Unknown operation.");
        }
    }

    private static PlanRuleException Missing(string what) => new("invalid_operation", $"The operation needs the {what}.");

    // A task written by a model or a request carries no state of its own.
    private static PlanTask Fresh(PlanTask task, string? parentId) => new(task.Id, task.Title, task.Instructions, task.Assignee)
    {
        DependsOn = task.DependsOn,
        DoneWhen = task.DoneWhen,
        ModelOverride = task.ModelOverride,
        Effort = task.Effort,
        ExclusiveResource = task.ExclusiveResource,
        EstimatedUsd = task.EstimatedUsd,
        CostShareUsd = task.CostShareUsd,
        MaxAttempts = task.MaxAttempts,
        ParentTaskId = parentId
    };
}
