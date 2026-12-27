using System.Globalization;
using Lari.AI.Core.Evaluation.Domain;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>Builds the quality dashboard from stored runs and ratings. Pure: the same input gives the same dashboard.</summary>
public static class EvalDashboardBuilder
{
    private const string NoValue = "unknown";

    /// <summary>Builds the dashboard of the runs that started, and the ratings that were given, inside the period.</summary>
    public static EvalDashboard Build(IEnumerable<EvalRunRecord> runs, IEnumerable<EvalFeedback> feedback, DateTimeOffset from, DateTimeOffset to)
    {
        var finished = runs.Where(r => r.Report is not null && r.StartedAt >= from && r.StartedAt <= to).ToList();
        var results = finished.SelectMany(r => r.Report!.Results.Select(x => (Run: r, Result: x))).ToList();

        var versions = finished
            .GroupBy(r => string.IsNullOrWhiteSpace(r.Version) ? NoValue : r.Version!)
            .Select(g =>
            {
                var all = g.SelectMany(r => r.Report!.Results).ToList();
                return new EvalVersionPoint(g.Key, g.Min(r => r.StartedAt), g.Count(), all.Count, Rate(all), all.Count == 0 ? 0 : all.Average(x => x.Cost));
            })
            .OrderBy(v => v.FirstRunAt).ToList();

        var cases = results.GroupBy(x => x.Result.CaseId).Select(g =>
        {
            var all = g.Select(x => x.Result).ToList();
            var rate = Rate(all);
            var (low, high) = Wilson(all.Count(r => r.Failures.Count == 0), all.Count);
            var perRun = g.GroupBy(x => x.Run.Id).OrderBy(x => x.First().Run.StartedAt).Select(x => Rate(x.Select(y => y.Result).ToList())).ToList();
            double? previous = perRun.Count >= 2 ? perRun[^2] : null;
            return new EvalCasePoint(g.Key, all.Count, rate, rate is > 0 and < 1, all.Average(x => x.Cost), low, high, previous, previous is { } before && perRun[^1] < before);
        }).OrderBy(c => c.PassRate).ThenBy(c => c.CaseId, StringComparer.Ordinal).ToList();

        var failures = results.SelectMany(x => x.Result.Failures).GroupBy(f => f)
            .Select(g => new EvalFailureCount(g.Key, g.Count())).OrderByDescending(f => f.Count).ThenBy(f => f.Check, StringComparer.Ordinal).ToList();

        var costs = results.GroupBy(x => DateOnly.FromDateTime(x.Run.StartedAt.UtcDateTime))
            .Select(g => new EvalCostPoint(g.Key, g.Sum(x => x.Result.Cost))).OrderBy(c => c.Day).ToList();

        var rated = feedback.Where(f => f.CreatedAt >= from && f.CreatedAt <= to).ToList();
        var summary = new EvalFeedbackSummary(
            rated.Count,
            rated.Count(f => f.Rating == EvalRating.Up),
            rated.Count(f => f.Rating == EvalRating.Down),
            Count(rated, f => [string.IsNullOrWhiteSpace(f.Agent) ? NoValue : f.Agent!]),
            Count(rated.Where(f => f.Rating == EvalRating.Down), f => f.Reasons.Count == 0 ? [NoValue] : f.Reasons),
            Count(rated, f => [Week(f.CreatedAt)]).OrderBy(x => x.Label, StringComparer.Ordinal).ToList());

        var executions = results.Count;
        return new EvalDashboard(from, to, finished.Count, executions, Rate(results.Select(x => x.Result).ToList()),
            results.Sum(x => x.Result.Cost), versions, cases, failures, summary, costs);
    }

    /// <summary>The 95% Wilson score interval of a pass rate.</summary>
    internal static (double Low, double High) Wilson(int passed, int total) => EvalStatistics.Wilson(passed, total);

    private static double Rate(IReadOnlyCollection<EvalCaseResult> results)
        => results.Count == 0 ? 0 : Math.Round((double)results.Count(r => r.Failures.Count == 0) / results.Count, 4);

    private static IReadOnlyList<EvalRatingCount> Count(IEnumerable<EvalFeedback> items, Func<EvalFeedback, IEnumerable<string>> labels)
        => items.SelectMany(f => labels(f).Select(l => (Label: l, f.Rating))).GroupBy(x => x.Label)
            .Select(g => new EvalRatingCount(g.Key, g.Count(x => x.Rating == EvalRating.Up), g.Count(x => x.Rating == EvalRating.Down)))
            .OrderByDescending(x => x.Up + x.Down).ThenBy(x => x.Label, StringComparer.Ordinal).ToList();

    private static string Week(DateTimeOffset at)
    {
        var date = at.UtcDateTime.Date;
        return $"{ISOWeek.GetYear(date)}-W{ISOWeek.GetWeekOfYear(date):00}";
    }
}
