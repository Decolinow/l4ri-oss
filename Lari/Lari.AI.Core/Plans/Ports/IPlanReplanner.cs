using Lari.AI.Core.Plans.Domain;

namespace Lari.AI.Core.Plans.Ports;

/// <summary>Why a plan is changed.</summary>
public enum PlanReplanTrigger
{
    /// <summary>A task used up its attempts or retries.</summary>
    TaskFailed,
    /// <summary>A criterion cannot apply to the task.</summary>
    VerdictFailed,
    /// <summary>A question got no answer in time.</summary>
    QuestionTimedOut,
    /// <summary>A person asked.</summary>
    PersonRequested,
    /// <summary>The check of the whole plan failed.</summary>
    OutcomeNotMet
}

/// <summary>One reason to change a plan.</summary>
/// <param name="Trigger">What happened.</param>
/// <param name="Detail">The reasons in words.</param>
/// <param name="TaskId">The task, when it is about one.</param>
public sealed record PlanReplanCause(PlanReplanTrigger Trigger, string Detail, string? TaskId = null);

/// <summary>The changes a replanner proposes; the caller applies them with <see cref="PlanEditor"/>.</summary>
/// <param name="Operations">The changes; empty when it has none.</param>
/// <param name="Reason">Why, for the journal.</param>
/// <param name="RequiresApproval">Whether applying them needs a new approval.</param>
/// <param name="CostUsd">What the replan cost.</param>
public sealed record PlanReplan(IReadOnlyList<PlanOperation> Operations, string Reason, bool RequiresApproval = false, decimal CostUsd = 0);

/// <summary>Proposes a better plan after a failure. It only changes what is not finished.</summary>
public interface IPlanReplanner
{
    /// <summary>Proposes changes for the causes.</summary>
    ValueTask<PlanReplan> ReplanAsync(WorkPlan plan, IReadOnlyList<PlanReplanCause> causes, CancellationToken cancellationToken = default);
}
