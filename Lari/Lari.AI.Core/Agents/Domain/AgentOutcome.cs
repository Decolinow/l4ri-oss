namespace Lari.AI.Core.Agents.Domain;

/// <summary>One criterion a deliverable is scored against (see <see cref="AgentOutcome"/>).</summary>
/// <param name="Name">Short name shown in events and in the feedback to the agent.</param>
/// <param name="Description">What the reviewer checks.</param>
public sealed record OutcomeCriterion(string Name, string Description = "");

/// <summary>
/// "Work until it passes": after the final answer a separate reviewer scores it from 1 to 10 on each criterion. An answer that
/// does not pass goes back to the agent with the reasons, and the agent writes it again. Set on <see cref="AgentDefinition.Outcome"/>.
/// </summary>
/// <param name="Criteria">The rubric, 1 to <see cref="MaxCriteria"/> criteria (5 to 10 work best).</param>
/// <param name="MaxAttempts">Most answers that are reviewed, the first one included; 1 to <see cref="MaxAttemptsLimit"/>. 1 scores without revising.</param>
/// <param name="PassScore">Lowest average score that passes.</param>
/// <param name="MinCriterionScore">Lowest score any single criterion may have in a passing answer.</param>
/// <param name="ChatClientName">Chat client (provider) of the reviewer; <c>null</c> uses the agent's.</param>
/// <param name="ModelId">Model of the reviewer, the agent's model or a more capable one; <c>null</c> uses the agent's model, or the client's default when <paramref name="ChatClientName"/> is set.</param>
/// <param name="MaxCostUsd">Stops revising once the run has spent this much, in USD, from the first review on (reviews and revisions); <c>null</c> leaves only the other limits.</param>
public sealed record AgentOutcome(
    IReadOnlyList<OutcomeCriterion> Criteria,
    int MaxAttempts = 3,
    double PassScore = 8,
    int MinCriterionScore = 5,
    string? ChatClientName = null,
    string? ModelId = null,
    decimal? MaxCostUsd = null)
{
    /// <summary>The most criteria a rubric may have.</summary>
    public const int MaxCriteria = 10;

    /// <summary>The largest accepted <see cref="MaxAttempts"/>.</summary>
    public const int MaxAttemptsLimit = 5;

    /// <summary>The first problem with this outcome, or <c>null</c> when it can be applied.</summary>
    public string? Validate()
    {
        if (Criteria is not { Count: > 0 and <= MaxCriteria } || Criteria.Any(criterion => string.IsNullOrWhiteSpace(criterion?.Name)))
        {
            return $"An outcome needs 1 to {MaxCriteria} named criteria.";
        }

        if (MaxAttempts is < 1 or > MaxAttemptsLimit)
        {
            return $"MaxAttempts must be between 1 and {MaxAttemptsLimit}.";
        }

        if (PassScore is not (>= 1 and <= 10) || MinCriterionScore is < 1 or > 10)
        {
            return "The pass scores must be between 1 and 10.";
        }

        return MaxCostUsd < 0 ? "MaxCostUsd cannot be negative." : null;
    }
}
