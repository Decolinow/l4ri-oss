using Lari.AI.Core.Plans.Domain;

namespace Lari.AI.Core.Plans.Ports;

/// <summary>The answer of a check.</summary>
/// <param name="Verdict">The result.</param>
/// <param name="Criteria">The outcome of each criterion; the reasons of a revision go back to the assignee.</param>
/// <param name="CostUsd">What the check cost.</param>
public sealed record PlanVerification(PlanVerdict Verdict, IReadOnlyList<CriterionVerdict> Criteria, decimal CostUsd = 0);

/// <summary>Checks work by someone who did not do it.</summary>
public interface IPlanTaskVerifier
{
    /// <summary>
    /// Checks every done criterion of a task in verification. A human criterion without a
    /// <see cref="TaskAttempt.HumanDecision"/> gives <see cref="PlanVerdict.NeedsHuman"/>.
    /// </summary>
    ValueTask<PlanVerification> VerifyTaskAsync(WorkPlan plan, PlanTask task, CancellationToken cancellationToken = default);

    /// <summary>Checks <see cref="WorkPlan.Outcome"/> of the whole plan; satisfied when there is none.</summary>
    ValueTask<PlanVerification> VerifyPlanAsync(WorkPlan plan, CancellationToken cancellationToken = default);
}
