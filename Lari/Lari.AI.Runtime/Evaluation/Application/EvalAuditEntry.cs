using Lari.AI.Core.Evaluation.Domain;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>
/// What an audit trail keeps of an eval run: who started it, what it ran, and what it cost. It never holds the input or the answer of
/// any model, a check note, or the text of an error, because those come from conversations.
/// </summary>
/// <param name="RunId">The run.</param>
/// <param name="TenantId">The tenant it ran for.</param>
/// <param name="StartedBy">The user that started it.</param>
/// <param name="State">How it ended, or <c>Running</c>.</param>
/// <param name="StartedAt">When it started.</param>
/// <param name="EndedAt">When it ended.</param>
/// <param name="Suite">The case ids asked for; empty means all of them.</param>
/// <param name="Rounds">The rounds asked for.</param>
/// <param name="CasesRun">The distinct case ids that produced a result.</param>
/// <param name="Results">How many results (case and round) were produced.</param>
/// <param name="FailedResults">How many of them had a failed check or an error.</param>
/// <param name="TotalCost">The cost in USD, judge included.</param>
/// <param name="BudgetExceeded">The limit that stopped it early, if any.</param>
/// <param name="ErrorType">The type of the error that stopped it, without its message.</param>
/// <param name="ResumedFromRunId">The run it repeats.</param>
/// <param name="Metadata">The labels recorded with it (prompt hash, model).</param>
public sealed record EvalAuditEntry(
    string RunId,
    string TenantId,
    string StartedBy,
    string State,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    IReadOnlyList<string> Suite,
    int Rounds,
    IReadOnlyList<string> CasesRun,
    int Results,
    int FailedResults,
    decimal TotalCost,
    string? BudgetExceeded,
    string? ErrorType,
    string? ResumedFromRunId,
    IReadOnlyDictionary<string, string> Metadata)
{
    /// <summary>The audit entry of a run, as it stands now.</summary>
    public static EvalAuditEntry From(EvalRunRecord run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var results = run.Report?.Results ?? run.Matrix?.Cells.SelectMany(c => c.Report.Results).ToList() ?? [];
        return new EvalAuditEntry(
            run.Id,
            run.TenantId,
            run.StartedBy,
            run.State,
            run.StartedAt,
            run.EndedAt,
            run.CaseIds,
            run.Rounds,
            results.Select(r => r.CaseId).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToList(),
            results.Count,
            results.Count(r => r.Failures.Count > 0),
            run.Report?.TotalCost ?? run.Matrix?.TotalCost ?? 0m,
            run.Report?.BudgetExceeded ?? run.Matrix?.BudgetExceeded,
            ErrorTypeOf(run.Error),
            run.ResumedFromRunId,
            run.Metadata ?? new Dictionary<string, string>());
    }

    // The errors of a job read "TypeName: message"; only the type is kept.
    private static string? ErrorTypeOf(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return null;
        }

        var colon = error.IndexOf(':', StringComparison.Ordinal);
        var head = colon > 0 ? error[..colon] : error;
        return head.Length is > 0 and <= 80 && head.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '`') ? head : "Error";
    }
}
