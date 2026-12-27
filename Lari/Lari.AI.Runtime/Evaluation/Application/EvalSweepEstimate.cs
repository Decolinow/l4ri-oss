using Lari.AI.Core.Evaluation.Domain;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>What a sweep is expected to cost before it starts.</summary>
/// <param name="EstimatedCostUsd">The estimate in US dollars; <c>null</c> when no earlier run says what a case costs.</param>
/// <param name="Runs">The case runs the sweep starts with; rounds added for unstable cases are not counted.</param>
/// <param name="CellsWithoutHistory">Cells of a model no earlier sweep ran, priced with the average of all earlier runs.</param>
public sealed record EvalSweepEstimate(decimal? EstimatedCostUsd, int Runs, int CellsWithoutHistory)
{
    /// <summary>
    /// Estimates the sweep from earlier runs: per cell, the mean cost of a case run of the same model and effort, else of the
    /// same model, else of any run. Runs a resumed sweep already has are not counted.
    /// </summary>
    public static EvalSweepEstimate From(IReadOnlyList<EvalCase> cases, EvalRunOptions options, IReadOnlyList<EvalRunRecord> history)
    {
        ArgumentNullException.ThrowIfNull(cases);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(history);
        var ids = cases.Where(c => options.CaseIds.Count == 0 || options.CaseIds.Contains(c.Id)).Select(c => c.Id).ToList();
        var earlier = history.SelectMany(run => run.Matrix?.Cells ?? []).ToList();
        var any = earlier.SelectMany(c => c.Report.Results).Concat(history.SelectMany(run => run.Report?.Results ?? [])).ToList();

        var runs = 0;
        var unknown = 0;
        decimal total = 0m;
        var priced = true;
        foreach (var cell in options.Matrix)
        {
            var ready = options.Resume?.Cells.FirstOrDefault(c => c.Cell == cell)?.Report.Results
                .Where(r => r.Error is null && r.Checks.All(k => k.Passed is not null)).ToList() ?? [];
            var missing = ids.Sum(id => Math.Max(0, options.Rounds - ready.Count(r => r.CaseId == id)));
            var same = earlier.Where(c => c.Cell.Model == cell.Model && c.Cell.Effort == cell.Effort).SelectMany(c => c.Report.Results).ToList();
            if (same.Count == 0)
            {
                same = earlier.Where(c => c.Cell.Model == cell.Model).SelectMany(c => c.Report.Results).ToList();
            }

            if (same.Count == 0)
            {
                unknown++;
                same = any;
            }

            runs += missing;
            if (same.Count > 0)
            {
                total += missing * same.Average(r => r.Cost);
            }
            else
            {
                priced &= missing == 0;
            }
        }

        return new EvalSweepEstimate(priced ? Math.Round(total, 4) : null, runs, unknown);
    }
}
