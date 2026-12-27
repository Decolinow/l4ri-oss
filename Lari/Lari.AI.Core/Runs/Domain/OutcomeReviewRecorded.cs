using Lari.AI.Core.Agents.Ports;

namespace Lari.AI.Core.Runs.Domain;

/// <summary><c>Data</c> of <see cref="AgentRunEventType.OutcomeEvaluated"/>.</summary>
/// <param name="Attempt">Number of the reviewed answer, from 1.</param>
/// <param name="MaxAttempts">Most answers the outcome reviews.</param>
/// <param name="Passed">Whether the answer passed.</param>
/// <param name="Score">Average score, or <c>null</c> when the answer was not reviewed.</param>
/// <param name="Criteria">Score and reason of each criterion.</param>
/// <param name="Stopped">
/// Why a failing or unreviewed answer is delivered as it is: <c>max_attempts</c>, <c>cost_limit</c>, <c>run_limit</c>, <c>budget</c>,
/// <c>evaluator_failed</c> or <c>invalid_outcome</c>. <c>null</c> when it passed or goes back to the agent.
/// </param>
public sealed record OutcomeReviewRecorded(
    int Attempt,
    int MaxAttempts,
    bool Passed,
    double? Score,
    IReadOnlyList<OutcomeCriterionScore> Criteria,
    string? Stopped = null);
