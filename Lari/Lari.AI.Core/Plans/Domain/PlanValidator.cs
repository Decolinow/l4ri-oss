using Lari.AI.Core.Tools.Domain;

namespace Lari.AI.Core.Plans.Domain;

/// <summary>Something wrong with a plan.</summary>
/// <param name="Code">A stable machine code.</param>
/// <param name="Message">What is wrong, in words.</param>
/// <param name="TaskId">The task, when it is about one.</param>
public sealed record PlanProblem(string Code, string Message, string? TaskId = null);

/// <summary>What the validator asks the host. A member left null is not checked.</summary>
public sealed record PlanValidationContext
{
    /// <summary>Whether the owner may use the agent.</summary>
    public Func<Guid, bool>? CanUseAgent { get; init; }
    /// <summary>Whether the agent allows the model as an override.</summary>
    public Func<Guid, string, bool>? IsModelAllowed { get; init; }
    /// <summary>The risk of a tool, or <c>null</c> when there is no such tool.</summary>
    public Func<string, ToolRisk?>? RiskOfTool { get; init; }
}

/// <summary>Checks the tasks of a plan before it may run.</summary>
public static class PlanValidator
{
    /// <summary>Every problem of the plan; empty when it can be submitted.</summary>
    public static IReadOnlyList<PlanProblem> Validate(WorkPlan plan, PlanValidationContext? context = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        context ??= new PlanValidationContext();
        var problems = new List<PlanProblem>();
        var limits = plan.Limits;

        if (limits.Validate() is { } limitProblem) problems.Add(new("invalid_limits", limitProblem));
        if (plan.Outcome?.Validate() is { } outcomeProblem) problems.Add(new("invalid_outcome", outcomeProblem));
        if (plan.Tasks.Count == 0) problems.Add(new("no_tasks", "The plan has no task."));
        // Skipped tasks (split or left out) do not count against the limit of the plan.
        var live = plan.Tasks.Where(t => t.Status != PlanTaskStatus.Skipped).ToList();
        if (live.Count > limits.MaxTasks || plan.Tasks.Count > PlanConstants.MaxTasks)
        {
            problems.Add(new("too_many_tasks", $"The plan has more than {limits.MaxTasks} tasks."));
        }

        var byId = new Dictionary<string, PlanTask>(StringComparer.Ordinal);
        foreach (var task in plan.Tasks)
        {
            if (!IsValidTaskId(task.Id)) problems.Add(new("invalid_id", "A task id uses up to 32 lower-case letters, digits, '-' or '_'.", task.Id));
            if (!byId.TryAdd(task.Id, task)) problems.Add(new("duplicate_id", $"Two tasks have the id {task.Id}.", task.Id));
        }

        foreach (var task in live)
        {
            ValidateTask(plan, task, byId, context, problems);
        }

        foreach (var id in InCycle(byId))
        {
            problems.Add(new("cycle", "The task is part of a dependency cycle.", id));
        }

        var estimated = live.Sum(t => t.EstimatedUsd);
        if (estimated > limits.MaxPlanCostUsd)
        {
            problems.Add(new("cost_over_limit", $"The estimated cost {estimated} USD is above the limit of {limits.MaxPlanCostUsd} USD."));
        }

        return problems;
    }

    private static void ValidateTask(WorkPlan plan, PlanTask task, Dictionary<string, PlanTask> byId, PlanValidationContext context, List<PlanProblem> problems)
    {
        void Add(string code, string message) => problems.Add(new(code, message, task.Id));

        if (string.IsNullOrWhiteSpace(task.Title)) Add("missing_title", "The task has no title.");
        if (string.IsNullOrWhiteSpace(task.Instructions)) Add("missing_instructions", "The task has no instructions.");
        foreach (var dependency in task.DependsOn)
        {
            if (dependency == task.Id) Add("self_dependency", "The task depends on itself.");
            else if (!byId.ContainsKey(dependency)) Add("unknown_dependency", $"The task depends on {dependency}, which does not exist.");
        }

        if (task.DoneWhen.Count == 0) Add("missing_done_check", "The task has no done criterion that someone else can check.");
        foreach (var check in task.DoneWhen)
        {
            if (check.Validate() is { } checkProblem) Add("invalid_done_check", checkProblem);
            else if (check.Kind == DoneCheckKind.ToolCheck && context.RiskOfTool is { } riskOf && riskOf(check.ToolName!) != ToolRisk.ReadOnly)
            {
                Add("invalid_done_check", $"The tool {check.ToolName} does not exist or is not read-only.");
            }
        }

        var assignee = task.Assignee;
        var agentId = assignee.Kind switch
        {
            PlanAssigneeKind.Agent => assignee.AgentId,
            PlanAssigneeKind.Self => plan.RequestingAgentId,
            _ => null
        };
        if (assignee.Kind == PlanAssigneeKind.Human)
        {
            if (string.IsNullOrWhiteSpace(assignee.Role)) Add("invalid_assignee", "A human assignee needs a role.");
        }
        else if (agentId is not { } id)
        {
            Add("invalid_assignee", "The task has no agent to run it.");
        }
        else if (context.CanUseAgent?.Invoke(id) == false)
        {
            Add("assignee_not_allowed", "The owner of the plan may not use that agent.");
        }
        else if (task.ModelOverride is { } model && context.IsModelAllowed?.Invoke(id, model) == false)
        {
            Add("invalid_model", $"The agent does not allow the model {model}.");
        }

        if (task.MaxAttempts is < 1 or > 5) Add("invalid_max_attempts", "MaxAttempts must be between 1 and 5.");
        if (task.EstimatedUsd < 0 || task.CostShareUsd < 0) Add("invalid_cost", "Costs cannot be negative.");

        var depth = 0;
        for (var parent = task.ParentTaskId; parent is not null && depth <= PlanConstants.MaxSplitDepth; depth++)
        {
            if (!byId.TryGetValue(parent, out var next))
            {
                Add("unknown_parent", $"The parent task {parent} does not exist.");
                break;
            }

            parent = next.ParentTaskId;
        }

        if (depth > PlanConstants.MaxSplitDepth) Add("split_depth", $"Tasks are split at most {PlanConstants.MaxSplitDepth} levels deep.");
    }

    /// <summary>Whether the text is a legal task id.</summary>
    public static bool IsValidTaskId(string? id)
        => id is { Length: > 0 and <= PlanConstants.MaxTaskIdLength }
            && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_');

    // The tasks that reach themselves through their dependencies (a self dependency is reported on its own).
    private static IReadOnlyList<string> InCycle(Dictionary<string, PlanTask> byId)
    {
        bool Reaches(string from, string target, HashSet<string> seen)
            => byId[from].DependsOn.Any(d => d != from && byId.ContainsKey(d) && (d == target || (seen.Add(d) && Reaches(d, target, seen))));

        return byId.Keys.Where(id => Reaches(id, id, new HashSet<string>(StringComparer.Ordinal))).ToList();
    }
}
