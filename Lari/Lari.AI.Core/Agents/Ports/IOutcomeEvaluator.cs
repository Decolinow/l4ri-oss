using Lari.AI.Core.Agents.Domain;
using Microsoft.Extensions.AI;

namespace Lari.AI.Core.Agents.Ports;

/// <summary>What a reviewer is asked to score.</summary>
/// <param name="TenantId">Tenant of the run.</param>
/// <param name="Agent">The agent that wrote the answer.</param>
/// <param name="Task">The input of the run.</param>
/// <param name="Deliverable">The final answer of the agent.</param>
/// <param name="Outcome">The rubric and the reviewer settings.</param>
public sealed record OutcomeEvaluationRequest(
    string TenantId,
    AgentDefinition Agent,
    string Task,
    string Deliverable,
    AgentOutcome Outcome);

/// <summary>The score of one criterion.</summary>
/// <param name="Criterion">Name of the criterion.</param>
/// <param name="Score">From 1 to 10.</param>
/// <param name="Reason">Why, in one or two sentences.</param>
public sealed record OutcomeCriterionScore(string Criterion, int Score, string Reason);

/// <summary>The answer of a reviewer.</summary>
/// <param name="Scores">One score for each criterion, in the order of the rubric. Any other count means the deliverable was not reviewed.</param>
/// <param name="Usage">Tokens of the review call, so the run is charged for it; <c>null</c> when no model was called or it reported none.</param>
/// <param name="Provider">Provider of the review call.</param>
/// <param name="ModelId">Model of the review call.</param>
public sealed record OutcomeEvaluation(
    IReadOnlyList<OutcomeCriterionScore> Scores,
    UsageDetails? Usage = null,
    string? Provider = null,
    string? ModelId = null);

/// <summary>Scores a deliverable against the rubric of an <see cref="AgentOutcome"/>.</summary>
public interface IOutcomeEvaluator
{
    /// <summary>Scores the deliverable. A failure is thrown; the runtime then delivers the answer as not reviewed.</summary>
    Task<OutcomeEvaluation> EvaluateAsync(OutcomeEvaluationRequest request, CancellationToken cancellationToken = default);
}
