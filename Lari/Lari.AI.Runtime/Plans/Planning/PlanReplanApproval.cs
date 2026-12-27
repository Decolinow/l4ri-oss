using Lari.AI.Core.Plans.Domain;

namespace Lari.AI.Runtime.Plans.Planning;

/// <summary>Whether a change made by the planner needs a new approval.</summary>
public static class PlanReplanApproval
{
    /// <summary>
    /// True when the estimate grows above what was approved, a new assignee can write, or more than 30% of the tasks change. Never
    /// under <see cref="PlanApprovalMode.Never"/>.
    /// </summary>
    /// <param name="before">The plan before the change.</param>
    /// <param name="after">The plan after it.</param>
    /// <param name="changedTaskIds">The tasks added or changed.</param>
    /// <param name="writes">Whether an assignee has write tools.</param>
    public static bool IsRequired(WorkPlan before, WorkPlan after, IReadOnlyList<string> changedTaskIds, Func<PlanAssignee, bool> writes)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(changedTaskIds);
        ArgumentNullException.ThrowIfNull(writes);
        if (before.ApprovalMode == PlanApprovalMode.Never) return false;
        if (after.EstimatedUsd > (before.ApprovedEstimateUsd ?? before.EstimatedUsd)) return true;
        var known = before.Tasks.Select(t => t.Assignee).ToHashSet();
        if (after.Tasks.Any(t => !known.Contains(t.Assignee) && writes(t.Assignee))) return true;
        return changedTaskIds.Count > before.Tasks.Count * 0.3;
    }
}
