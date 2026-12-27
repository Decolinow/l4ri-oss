namespace Lari.AI.Core.Evaluation.Domain;

/// <summary>One cell of an eval sweep: the model, effort and prompt variant a throw-away copy of the agent runs with.</summary>
/// <param name="Model">The model of the copy.</param>
/// <param name="Effort">The effort level of the copy, as the provider names it; <c>null</c> keeps the agent's own.</param>
/// <param name="PromptVariant">The name of the prompt variant shown in the report; <c>null</c> for the agent's own prompt.</param>
/// <param name="SystemPrompt">The system prompt of the variant; <c>null</c> keeps the agent's own.</param>
public sealed record EvalMatrixCell(string Model, string? Effort = null, string? PromptVariant = null, string? SystemPrompt = null);

/// <summary>What one cell of a sweep produced. <c>Error</c> says why its copy of the agent could not be prepared.</summary>
public sealed record EvalCellResult(EvalMatrixCell Cell, EvalReport Report, string? Error = null)
{
    /// <summary>How many times a case ran in the cell, over all cases and rounds.</summary>
    public int Runs => Report.Results.Count;

    /// <summary>The runs that completed the task: no error, no failed check and no check left open.</summary>
    public int Completed => Report.Results.Count(IsCompleted);

    /// <summary>The runs with a check that nobody judged; they do not count as completed.</summary>
    public int Unjudged => Report.Results.Count(r => r.Checks.Any(c => c.Passed is null));

    /// <summary>The mean share of checks each run passed, from 0 to 1; a run with an error or without checks scores 0.</summary>
    public double Score => Runs == 0
        ? 0
        : Math.Round(Report.Results.Average(r => r.Error is null && r.Checks.Count > 0 ? (double)r.Checks.Count(c => c.Passed == true) / r.Checks.Count : 0), 4);

    /// <summary>The share of runs that completed the task.</summary>
    public double PassRate => Runs == 0 ? 0 : Math.Round((double)Completed / Runs, 4);

    /// <summary>The lower bound of the 95% Wilson interval of the pass rate.</summary>
    public double WilsonLow => EvalStatistics.Wilson(Completed, Runs).Low;

    /// <summary>The upper bound of the 95% Wilson interval of the pass rate.</summary>
    public double WilsonHigh => EvalStatistics.Wilson(Completed, Runs).High;

    /// <summary>What the agent spent (the judge excluded) divided by the completed runs, failures included in the spend; <c>null</c> when none completed.</summary>
    public decimal? CostPerCompletedTask => Completed == 0 ? null : Report.Results.Sum(r => r.Cost - r.JudgeCost) / Completed;

    /// <summary>Input plus output tokens of all runs of the cell.</summary>
    public long Tokens => Report.Results.Sum(r => r.Tokens);

    /// <summary>The median wall-clock time of a run in seconds; <c>null</c> when none was measured.</summary>
    public double? MedianSeconds
    {
        get
        {
            var times = Report.Results.Select(r => r.DurationSeconds).OfType<double>().Order().ToArray();
            return times.Length == 0 ? null : Math.Round((times[(times.Length - 1) / 2] + times[times.Length / 2]) / 2, 2);
        }
    }

    private static bool IsCompleted(EvalCaseResult result) => result.Error is null && result.Checks.All(c => c.Passed == true);
}

/// <summary>The result of an eval sweep. <c>Seed</c> ordered the answers the judge read.</summary>
public sealed record EvalMatrixReport(IReadOnlyList<EvalCellResult> Cells, int Seed, string? BudgetExceeded = null)
{
    /// <summary>What the whole sweep cost, the judge included.</summary>
    public decimal TotalCost => Cells.Sum(c => c.Report.TotalCost);
}
