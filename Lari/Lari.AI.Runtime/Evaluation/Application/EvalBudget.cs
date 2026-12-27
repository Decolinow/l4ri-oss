using Lari.AI.Core.Evaluation.Domain;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>Estimates what an eval run will cost before it starts.</summary>
public static class EvalBudget
{
    /// <summary>
    /// Estimates the cost in USD of running the cases for the rounds, from the mean cost of each case in an earlier report.
    /// A case the report does not know costs the report's overall mean per case. Returns <c>null</c> when there is no earlier cost to go by.
    /// </summary>
    public static decimal? Estimate(IReadOnlyList<string> caseIds, int rounds, EvalReport? previous)
    {
        if (previous is null || previous.Results.Count == 0 || caseIds.Count == 0 || rounds <= 0)
        {
            return null;
        }

        var means = previous.Results.GroupBy(r => r.CaseId).ToDictionary(g => g.Key, g => g.Average(r => r.Cost));
        var overall = means.Values.Average();
        return caseIds.Sum(id => means.TryGetValue(id, out var mean) ? mean : overall) * rounds;
    }
}
