using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Core.Evaluation.Domain;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>
/// Renders a stored eval run as JSON or Markdown. Only the rounds that failed carry a transcript, and every piece of text that came from
/// a conversation goes through <see cref="EvalMasker"/>.
/// </summary>
public static class EvalReportExporter
{
    /// <summary>The most characters of one answer an export keeps; a longer one is cut after masking, with a marker saying how much was left out.</summary>
    public const int MaxAnswerCharacters = 4000;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>The run as an indented JSON document.</summary>
    public static string ToJson(EvalRunRecord run)
    {
        var cases = Cases(run).Select(c => new
        {
            caseId = c.Summary.CaseId,
            runs = c.Summary.Runs,
            passed = c.Summary.Passed,
            passRate = c.Summary.PassRate,
            wilsonLow = c.Summary.WilsonLow,
            wilsonHigh = c.Summary.WilsonHigh,
            stability = c.Summary.Stability.ToString(),
            suggestedRounds = c.Summary.SuggestedRounds,
            meanCost = c.Summary.MeanCost,
            failureCounts = c.Summary.FailureCounts,
            failures = c.Failed.Select(f => new
            {
                round = f.Round,
                failedChecks = f.Failures.Select(x => EvalMasker.Mask(x)).ToList(),
                notes = f.Checks.Where(k => k.Passed == false).Select(k => EvalMasker.Mask(k.Note)).ToList(),
                answers = f.Answers.Select(a => Clip(EvalMasker.Mask(a))).ToList(),
                runIds = f.RunIds ?? [],
            }).ToList(),
        }).ToList();

        return JsonSerializer.Serialize(new
        {
            id = run.Id,
            state = run.State,
            version = run.Version,
            startedAt = run.StartedAt,
            endedAt = run.EndedAt,
            rounds = run.Rounds,
            totalCost = run.Report?.TotalCost ?? 0m,
            budgetExceeded = run.Report?.BudgetExceeded,
            error = run.Error is null ? null : EvalMasker.Mask(run.Error),
            skipped = run.Report?.Skipped ?? [],
            cases,
            // A sweep has its table here instead of cases.
            matrix = run.Matrix is null ? null : JsonNode.Parse(MatrixToJson(run.Matrix)),
        }, JsonOptions);
    }

    /// <summary>The run as a Markdown document.</summary>
    public static string ToMarkdown(EvalRunRecord run)
    {
        var text = new StringBuilder();
        text.Append("# Eval run ").AppendLine(run.Id).AppendLine();
        text.Append("- State: ").AppendLine(run.State);
        text.Append("- Version: ").AppendLine(run.Version ?? "unknown");
        text.Append("- Started: ").AppendLine(run.StartedAt.ToString("u", CultureInfo.InvariantCulture));
        text.Append("- Rounds: ").AppendLine(run.Rounds.ToString(CultureInfo.InvariantCulture));
        if (run.Matrix is not null)
        {
            return text.AppendLine().Append(MatrixToMarkdown(run.Matrix)).ToString();
        }

        if (run.Report is null)
        {
            text.AppendLine().AppendLine("This run has no report.");
            return text.ToString();
        }

        text.Append("- Total cost (USD): ").AppendLine(run.Report.TotalCost.ToString("0.0000", CultureInfo.InvariantCulture));
        if (run.Report.BudgetExceeded is not null)
        {
            text.Append("- Stopped early: ").AppendLine(run.Report.BudgetExceeded);
        }

        text.AppendLine().AppendLine("| Case | Runs | Passed | Pass rate | 95% interval | Stability | Suggested rounds |");
        text.AppendLine("| --- | ---: | ---: | ---: | --- | --- | ---: |");
        var cases = Cases(run);
        foreach (var c in cases)
        {
            var s = c.Summary;
            text.Append("| ").Append(s.CaseId).Append(" | ").Append(s.Runs).Append(" | ").Append(s.Passed).Append(" | ")
                .Append(s.PassRate.ToString("P0", CultureInfo.InvariantCulture)).Append(" | ")
                .Append(s.WilsonLow.ToString("0.00", CultureInfo.InvariantCulture)).Append(" to ").Append(s.WilsonHigh.ToString("0.00", CultureInfo.InvariantCulture)).Append(" | ")
                .Append(s.Stability).Append(" | ").Append(s.SuggestedRounds).AppendLine(" |");
        }

        foreach (var c in cases.Where(x => x.Failed.Count > 0))
        {
            text.AppendLine().Append("## ").AppendLine(c.Summary.CaseId);
            foreach (var f in c.Failed)
            {
                text.AppendLine().Append("Round ").Append(f.Round).Append(": ").AppendLine(string.Join(", ", f.Failures.Select(x => EvalMasker.Mask(x))));
                foreach (var note in f.Checks.Where(k => k.Passed == false && !string.IsNullOrWhiteSpace(k.Note)))
                {
                    text.Append("- ").Append(note.Name).Append(": ").AppendLine(EvalMasker.Mask(note.Note));
                }

                foreach (var answer in f.Answers)
                {
                    text.AppendLine().AppendLine("> " + Clip(EvalMasker.Mask(answer)).Replace("\n", "\n> ", StringComparison.Ordinal));
                }
            }
        }

        if (run.Report.Skipped.Count > 0)
        {
            text.AppendLine().AppendLine("## Skipped").AppendLine();
            foreach (var skipped in run.Report.Skipped)
            {
                text.Append("- ").AppendLine(skipped);
            }
        }

        return text.ToString();
    }

    /// <summary>A sweep as an indented JSON document: one row per cell. Answers are left out; export a cell's report to read them.</summary>
    public static string MatrixToJson(EvalMatrixReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        return JsonSerializer.Serialize(new
        {
            seed = report.Seed,
            totalCost = report.TotalCost,
            budgetExceeded = report.BudgetExceeded,
            cells = report.Cells.Select(c => new
            {
                model = c.Cell.Model,
                effort = c.Cell.Effort,
                promptVariant = c.Cell.PromptVariant,
                runs = c.Runs,
                passed = c.Completed,
                unjudged = c.Unjudged,
                score = c.Score,
                passRate = c.PassRate,
                wilsonLow = c.WilsonLow,
                wilsonHigh = c.WilsonHigh,
                costPerCompletedTask = c.CostPerCompletedTask,
                medianSeconds = c.MedianSeconds,
                tokens = c.Tokens,
                error = c.Error is null ? null : EvalMasker.Mask(c.Error),
                skipped = c.Report.Skipped,
            }),
        }, JsonOptions);
    }

    /// <summary>A sweep as a Markdown table with one row per cell, in the order of the matrix.</summary>
    public static string MatrixToMarkdown(EvalMatrixReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var text = new StringBuilder();
        text.AppendLine("# Eval sweep").AppendLine();
        text.Append("- Total cost (USD): ").AppendLine(report.TotalCost.ToString("0.0000", CultureInfo.InvariantCulture));
        text.Append("- Judge order seed: ").AppendLine(report.Seed.ToString(CultureInfo.InvariantCulture));
        if (report.BudgetExceeded is not null)
        {
            text.Append("- Stopped early: ").AppendLine(report.BudgetExceeded);
        }

        text.AppendLine().AppendLine("| Model | Effort | Prompt | Runs | Passed | Unjudged | Score | Pass rate | 95% interval | Cost per completed task (USD) | Median time (s) | Tokens |");
        text.AppendLine("| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | --- | ---: | ---: | ---: |");
        foreach (var c in report.Cells)
        {
            text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {c.Cell.Model} | {c.Cell.Effort ?? "-"} | {c.Cell.PromptVariant ?? "-"} | {c.Runs} | {c.Completed} | {c.Unjudged} | {c.Score:0.00} | {c.PassRate:P0} | {c.WilsonLow:0.00} to {c.WilsonHigh:0.00} | {c.CostPerCompletedTask?.ToString("0.0000", CultureInfo.InvariantCulture) ?? "-"} | {c.MedianSeconds?.ToString("0.0", CultureInfo.InvariantCulture) ?? "-"} | {c.Tokens} |"));
        }

        foreach (var c in report.Cells.Where(x => x.Error is not null))
        {
            text.AppendLine().Append(c.Cell.Model).Append(' ').Append(c.Cell.Effort).Append(": ").AppendLine(EvalMasker.Mask(c.Error!));
        }

        return text.ToString();
    }

    // Mask first, clip second: a masked value that straddles the cut can never leak half of itself.
    private static string Clip(string masked) => EvalRunner.Clip(masked, MaxAnswerCharacters);

    private static List<(EvalCaseSummary Summary, List<EvalCaseResult> Failed)> Cases(EvalRunRecord run)
        => run.Report is null
            ? []
            : run.Report.Summaries.OrderBy(s => s.CaseId, StringComparer.Ordinal)
                .Select(s => (s, run.Report.Results.Where(r => r.CaseId == s.CaseId && r.Failures.Count > 0).OrderBy(r => r.Round).ToList())).ToList();
}
