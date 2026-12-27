using Lari.AI.Core.Evaluation.Domain;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>One page of the results of a report, in the order the report keeps them (case id, then round).</summary>
/// <param name="Items">The results of the page.</param>
/// <param name="Total">How many results the report has.</param>
/// <param name="Skip">How many results were skipped.</param>
/// <param name="Take">The page size that was applied.</param>
public sealed record EvalReportPage(IReadOnlyList<EvalCaseResult> Items, int Total, int Skip, int Take)
{
    /// <summary>True when there are results after this page.</summary>
    public bool HasMore => Skip + Items.Count < Total;

    /// <summary>The <c>skip</c> of the next page, or <c>null</c> on the last one.</summary>
    public int? NextSkip => HasMore ? Skip + Items.Count : null;
}

/// <summary>Cuts a large report into pages, so an API does not have to send every answer of every round at once.</summary>
public static class EvalReportPaging
{
    /// <summary>The page size when none is given.</summary>
    public const int DefaultTake = 50;

    /// <summary>The largest page.</summary>
    public const int MaxTake = 200;

    /// <summary>
    /// Returns <paramref name="take"/> results from <paramref name="skip"/>, optionally only the failed ones or only one case. A negative skip counts as 0;
    /// a take outside 1 to 200 becomes the default or the largest page.
    /// </summary>
    public static EvalReportPage Page(EvalReport report, int skip = 0, int take = DefaultTake, bool onlyFailed = false, string? caseId = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        var size = take < 1 ? DefaultTake : Math.Min(take, MaxTake);
        var start = Math.Max(0, skip);
        var all = report.Results
            .Where(r => caseId is null || string.Equals(r.CaseId, caseId, StringComparison.Ordinal))
            .Where(r => !onlyFailed || r.Failures.Count > 0)
            .OrderBy(r => r.CaseId, StringComparer.Ordinal).ThenBy(r => r.Round)
            .ToList();
        return new EvalReportPage(all.Skip(start).Take(size).ToList(), all.Count, start, size);
    }
}
