namespace Lari.AI.Core.Plans.Domain;

/// <summary>Where user ids are kept in a <see cref="WorkPlan"/>, for store adapters that index and erase them.</summary>
public static class PlanUserData
{
    /// <summary>Owner, approver and the people who completed or checked a task, without repetition.</summary>
    public static IReadOnlyList<string> UserIds(WorkPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.Tasks
            .SelectMany(t => t.Attempts.Select(a => a.HumanDecision?.By).Append(t.ManualCompletion?.By))
            .Append(plan.OwnerUserId)
            .Append(plan.ApprovedBy)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The plan with <paramref name="userId"/> replaced by <paramref name="replacement"/> and, when the user owned it, without the task
    /// notes. The version is not changed: the store's compare-and-set does that.
    /// </summary>
    public static WorkPlan Erase(WorkPlan plan, string userId, string replacement)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var owned = plan.OwnerUserId == userId;
        string Swap(string value) => value == userId ? replacement : value;
        return plan with
        {
            OwnerUserId = Swap(plan.OwnerUserId),
            ApprovedBy = plan.ApprovedBy is null ? null : Swap(plan.ApprovedBy),
            Tasks =
            [
                .. plan.Tasks.Select(t => t with
                {
                    Notes = owned ? [] : t.Notes,
                    ManualCompletion = t.ManualCompletion is { } m ? m with { By = Swap(m.By) } : null,
                    Attempts = [.. t.Attempts.Select(a => a.HumanDecision is { } d ? a with { HumanDecision = d with { By = Swap(d.By) } } : a)]
                })
            ]
        };
    }
}
