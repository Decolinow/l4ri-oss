using Lari.AI.Core.Evaluation.Domain;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>How a case changed between two reports.</summary>
public enum EvalCaseTrend
{
    /// <summary>The pass rate moved by no more than the tolerance.</summary>
    Unchanged,

    /// <summary>The pass rate rose by more than the tolerance.</summary>
    Improved,

    /// <summary>The pass rate fell by more than the tolerance.</summary>
    Regressed,

    /// <summary>The case is only in the later report.</summary>
    New,

    /// <summary>The case is only in the earlier report: it was removed, skipped, or the run stopped before it.</summary>
    Removed,
}

/// <summary>One case of an <see cref="EvalReportComparison"/>. Rates and costs are <c>null</c> on the side where the case did not run.</summary>
public sealed record EvalCaseComparison(
    string CaseId,
    EvalCaseTrend Trend,
    double? BeforePassRate,
    double? AfterPassRate,
    decimal? BeforeMeanCost,
    decimal? AfterMeanCost,
    bool CostIncreased);

/// <summary>Two reports compared case by case.</summary>
public sealed record EvalReportComparison(IReadOnlyList<EvalCaseComparison> Cases, decimal BeforeTotalCost, decimal AfterTotalCost)
{
    /// <summary>The cases that got worse.</summary>
    public IReadOnlyList<string> RegressedCases => Cases.Where(c => c.Trend == EvalCaseTrend.Regressed).Select(c => c.CaseId).ToList();

    /// <summary>The cases that got better.</summary>
    public IReadOnlyList<string> ImprovedCases => Cases.Where(c => c.Trend == EvalCaseTrend.Improved).Select(c => c.CaseId).ToList();
}

/// <summary>Compares two eval reports case by case. Pure: the same two reports always give the same answer.</summary>
public static class EvalReportComparer
{
    /// <summary>The pass rate a case may lose before it counts as regressed (default 0.25: one round of four).</summary>
    public const double DefaultTolerance = 0.25;

    /// <summary>The factor a case's mean cost may grow by before <see cref="EvalCaseComparison.CostIncreased"/> is set (default 1.5).</summary>
    public const decimal DefaultCostFactor = 1.5m;

    /// <summary>Compares <paramref name="before"/> with <paramref name="after"/>; the cases are ordered by id.</summary>
    public static EvalReportComparison Compare(EvalReport before, EvalReport after, double tolerance = DefaultTolerance)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var b = before.Summaries.ToDictionary(s => s.CaseId, StringComparer.Ordinal);
        var a = after.Summaries.ToDictionary(s => s.CaseId, StringComparer.Ordinal);
        var cases = b.Keys.Union(a.Keys, StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).Select(id =>
        {
            var hasBefore = b.TryGetValue(id, out var sb);
            var hasAfter = a.TryGetValue(id, out var sa);
            if (!hasAfter)
            {
                return new EvalCaseComparison(id, EvalCaseTrend.Removed, sb!.PassRate, null, sb.MeanCost, null, false);
            }

            if (!hasBefore)
            {
                return new EvalCaseComparison(id, EvalCaseTrend.New, null, sa!.PassRate, null, sa.MeanCost, false);
            }

            var delta = sa!.PassRate - sb!.PassRate;
            var trend = delta < -tolerance ? EvalCaseTrend.Regressed : delta > tolerance ? EvalCaseTrend.Improved : EvalCaseTrend.Unchanged;
            var costUp = sb.MeanCost > 0 && sa.MeanCost > sb.MeanCost * DefaultCostFactor;
            return new EvalCaseComparison(id, trend, sb.PassRate, sa.PassRate, sb.MeanCost, sa.MeanCost, costUp);
        }).ToList();
        return new EvalReportComparison(cases, before.TotalCost, after.TotalCost);
    }
}

/// <summary>The verdict of measuring a run against a baseline.</summary>
/// <param name="Regressed">True when at least one case got worse.</param>
/// <param name="RegressedCases">The cases that got worse.</param>
/// <param name="MissingCases">Cases the baseline ran that this run did not (skipped, removed, or the run stopped early).</param>
/// <param name="Incomplete">True when the run stopped on its budget, so some cases were never reached.</param>
public sealed record EvalRegressionResult(bool Regressed, IReadOnlyList<string> RegressedCases, IReadOnlyList<string> MissingCases, bool Incomplete);

/// <summary>Decides whether a run regressed against a baseline report of the same suite.</summary>
public static class EvalRegression
{
    /// <summary>The default of <see cref="EvalRunOptions.MaxPassRateDrop"/>.</summary>
    public const double DefaultMaxPassRateDrop = EvalReportComparer.DefaultTolerance;

    /// <summary>
    /// Measures <paramref name="current"/> against <paramref name="baseline"/>. A case regressed when its pass rate fell by more than
    /// <paramref name="maxPassRateDrop"/>; a case the run never reached is listed as missing, not as regressed.
    /// </summary>
    public static EvalRegressionResult Evaluate(EvalReport baseline, EvalReport current, double maxPassRateDrop = DefaultMaxPassRateDrop)
    {
        var comparison = EvalReportComparer.Compare(baseline, current, maxPassRateDrop);
        var regressed = comparison.RegressedCases;
        var missing = comparison.Cases.Where(c => c.Trend == EvalCaseTrend.Removed).Select(c => c.CaseId).ToList();
        return new EvalRegressionResult(regressed.Count > 0, regressed, missing, current.BudgetExceeded is not null);
    }
}

/// <summary>Picks the cases a follow-up run should repeat.</summary>
public static class EvalRetry
{
    /// <summary>The cases that failed or errored in at least one round, ordered by id.</summary>
    public static IReadOnlyList<string> FailedCaseIds(EvalReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return report.Results.Where(r => r.Failures.Count > 0).Select(r => r.CaseId).Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal).ToList();
    }

    /// <summary>The cases of <paramref name="allCaseIds"/> that did not run every round of the report, because a budget stopped the run.</summary>
    public static IReadOnlyList<string> UnfinishedCaseIds(EvalReport report, IEnumerable<string> allCaseIds)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(allCaseIds);
        var ran = report.Results.GroupBy(r => r.CaseId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        return allCaseIds.Distinct(StringComparer.Ordinal)
            .Where(id => !report.Skipped.Any(s => s.StartsWith(id + ":", StringComparison.Ordinal)))
            .Where(id => ran.GetValueOrDefault(id) < report.Rounds)
            .OrderBy(id => id, StringComparer.Ordinal).ToList();
    }

    /// <summary>The cases a retry should run: the failed ones, plus the unfinished ones when <paramref name="includeUnfinished"/> is set.</summary>
    public static IReadOnlyList<string> CasesToRepeat(EvalReport report, IEnumerable<string> allCaseIds, bool includeUnfinished)
        => includeUnfinished
            ? FailedCaseIds(report).Union(UnfinishedCaseIds(report, allCaseIds), StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList()
            : FailedCaseIds(report);
}
