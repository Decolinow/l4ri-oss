using System.Globalization;
using System.Text;
using Lari.AI.Core.Plans.Domain;

namespace Lari.AI.Runtime.Plans.Verification;

/// <summary>The report of a finished plan, written from the stored plan without a model call.</summary>
public static class PlanFinalReport
{
    /// <summary>
    /// What was done, the outputs, cost, time, attempts and whether a person approved; pass it to <see cref="WorkPlan.Complete"/>.
    /// It never shows a user id: <paramref name="approverName"/> is the name of who approved, when known.
    /// <paramref name="language"/> is <c>pt-BR</c> or English.
    /// </summary>
    public static string Build(WorkPlan plan, DateTimeOffset now, string? language = null, string? approverName = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var pt = language?.StartsWith("pt", StringComparison.OrdinalIgnoreCase) == true;
        var culture = pt ? CultureInfo.GetCultureInfo("pt-BR") : CultureInfo.InvariantCulture;
        string Say(string english, string portuguese) => pt ? portuguese : english;
        var approval = plan.ApprovedBy is null
            ? Say("no approval needed", "sem necessidade de aprovação")
            : string.IsNullOrWhiteSpace(approverName)
                ? Say("approved by a person", "aprovado por uma pessoa")
                : Say($"approved by {approverName}", $"aprovado por {approverName}");
        var report = new StringBuilder()
            .Append(culture, $"# {plan.Title}\n\n{Say("Goal", "Objetivo")}: {plan.Goal}\n\n")
            .Append(culture, $"{Say("Cost", "Custo")}: {plan.SpentUsd:0.00} USD. ")
            .Append(culture, $"{Say("Time", "Tempo")}: {Elapsed(now - (plan.StartedAt ?? plan.CreatedAt))}. ")
            .Append(culture, $"{Say("Plan changes", "Alterações no plano")}: {plan.ReplanCount}. {Say("Approval", "Aprovação")}: {approval}.\n");
        if (plan.FinalCheck is { } check)
        {
            report.Append(culture, $"\n{Say("The final check did not pass; a person accepted the result.", "A conferência final não passou; uma pessoa aceitou o resultado.")}\n");
            foreach (var verdict in check.Failed) report.Append(culture, $"- {verdict.Criterion}: {verdict.Reason}\n");
        }

        foreach (var task in plan.Tasks)
        {
            var status = task.Status switch
            {
                PlanTaskStatus.Done => Say("Done", "Feita"),
                PlanTaskStatus.Skipped => Say("Skipped", "Pulada"),
                _ => task.Status.ToString()
            };
            report.Append(culture, $"\n## {task.Title}: {status} ({Say("attempts", "tentativas")}: {task.Attempts.Count})\n");
            if (task.SkippedReason is { } skipped) report.Append(culture, $"{Say("Skipped", "Pulada")}: {skipped}\n");
            if (task.ManualCompletion is { } manual)
            {
                report.Append(culture, $"{Say("Completed by hand", "Concluída à mão")}: {manual.Reason}\n");
            }

            if (task.Outputs is not { } outputs) continue;
            // Whole: a cut can fall inside a word or a mark-down mark and hides what was delivered.
            report.Append(culture, $"{outputs.Summary}\n");
            foreach (var artifact in outputs.Artifacts)
            {
                var kind = artifact.Kind switch
                {
                    PlanArtifactKind.File => Say("File", "Arquivo"),
                    PlanArtifactKind.Media => Say("Media", "Mídia"),
                    _ => Say("Record", "Registro")
                };
                report.Append(culture, $"- {kind}: {artifact.Name ?? artifact.Id}\n");
            }
        }

        return report.ToString();
    }

    private static string Elapsed(TimeSpan time)
    {
        var minutes = (int)time.TotalMinutes;
        if (time.TotalDays >= 1) return $"{time.Days} d {time.Hours} h {time.Minutes} min";
        if (time.TotalHours >= 1) return $"{time.Hours} h {time.Minutes} min";
        return minutes > 0 ? $"{minutes} min {time.Seconds} s" : $"{Math.Max(0, time.Seconds)} s";
    }
}
