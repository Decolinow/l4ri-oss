using System.Text;
using Lari.AI.Core.Plans.Domain;

namespace Lari.AI.Runtime.Plans.Scheduling;

/// <summary>
/// The texts a task run receives. The planner's transcript is never part of them. People read them as the question of the run, so they are
/// written in Portuguese when the language of the plan owner is Portuguese, in English otherwise.
/// </summary>
public static class PlanBriefing
{
    /// <summary>The longest summary of one dependency in a briefing.</summary>
    public const int MaxDependencyLength = 2000;

    /// <summary>The first message of a fresh run.</summary>
    public static string Fresh(WorkPlan plan, PlanTask task, string? language = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(task);
        var pt = IsPortuguese(language);
        var text = new StringBuilder();
        text.Append(pt ? "Você está fazendo uma tarefa de um plano maior.\n\nObjetivo do plano: " : "You are doing one task of a larger plan.\n\nPlan goal: ").Append(plan.Goal);
        text.Append(pt ? "\n\nSua tarefa: " : "\n\nYour task: ").Append(task.Title).Append('\n').Append(task.Instructions);
        text.Append(pt ? "\n\nPronta quando:" : "\n\nDone when:");
        foreach (var check in task.DoneWhen)
        {
            text.Append("\n- ").Append(check.Description);
            // What the reviewer scores, so the assignee knows it before delivering.
            if (check.Kind != DoneCheckKind.Rubric) continue;
            foreach (var criterion in check.Criteria)
            {
                text.Append("\n  * ").Append(criterion.Name);
                if (!string.IsNullOrWhiteSpace(criterion.Description)) text.Append(": ").Append(criterion.Description);
            }
        }

        foreach (var dependency in task.DependsOn.Select(plan.FindTask))
        {
            if (dependency is null) continue;
            text.Append(pt ? "\n\nResultado de \"" : "\n\nResult of \"").Append(dependency.Title).Append("\": ");
            var summary = dependency.Outputs?.Summary ?? dependency.SkippedReason ?? (pt ? "(sem resumo)" : "(no summary)");
            text.Append(summary.Length > MaxDependencyLength ? summary[..MaxDependencyLength] + (pt ? " [cortado]" : " [cut]") : summary);
            foreach (var artifact in dependency.Outputs?.Artifacts ?? [])
            {
                text.Append("\n- ").Append(artifact.Kind).Append(' ').Append(artifact.Id).Append(' ').Append(artifact.Name);
            }
        }

        AppendHistory(text, task, pt);
        AppendDelivery(text, pt);
        return text.ToString();
    }

    /// <summary>The first message of a run that repeats a task from one of its steps.</summary>
    public static string Again(WorkPlan plan, PlanTask task, string? language = null)
        => (IsPortuguese(language) ? "Refaça a tarefa a partir deste ponto.\n\n" : "Do the task again from this point.\n\n")
            + Fresh(plan, task, language);

    /// <summary>The follow-up of a run that already holds the briefing.</summary>
    public static string FollowUp(PlanTask task, string? language = null)
    {
        ArgumentNullException.ThrowIfNull(task);
        var pt = IsPortuguese(language);
        var text = new StringBuilder(pt ? "Continue a mesma tarefa de onde parou: " : "Continue the same task from where you stopped: ")
            .Append(task.Title).Append('.');
        AppendHistory(text, task, pt);
        AppendDelivery(text, pt);
        return text.ToString();
    }

    // The final answer is what gets checked: a report about a saved draft fails the check.
    private static void AppendDelivery(StringBuilder text, bool pt)
        => text.Append(pt
            ? "\n\nSua resposta final é a entrega: traga o conteúdo completo, sem relato nem metadados."
            : "\n\nYour final answer is the deliverable: give the complete content, with no account of what you did and no metadata.");

    private static bool IsPortuguese(string? language) => language?.StartsWith("pt", StringComparison.OrdinalIgnoreCase) == true;

    private static void AppendHistory(StringBuilder text, PlanTask task, bool pt)
    {
        var reasons = task.Attempts.LastOrDefault(a => a.VerdictReasons.Count > 0)?.VerdictReasons.Where(r => !r.Passed).ToList();
        if (reasons is { Count: > 0 })
        {
            text.Append(pt ? "\n\nA última verificação pediu mudanças:" : "\n\nThe last check asked for changes:");
            foreach (var reason in reasons)
            {
                text.Append("\n- ").Append(reason.Criterion).Append(": ").Append(reason.Reason);
            }
        }

        if (task.Notes.Count > 0)
        {
            text.Append(pt ? "\n\nAnotações do andamento:" : "\n\nProgress notes:");
            foreach (var note in task.Notes)
            {
                text.Append("\n- ").Append(note.Text);
            }
        }

        if (task.EffectsDone.Count > 0)
        {
            text.Append(pt ? "\n\nEstas mudanças já foram feitas. Não as repita:" : "\n\nThese changes were already made. Do not repeat them:");
            foreach (var effect in task.EffectsDone)
            {
                text.Append("\n- ").Append(effect.ToolName).Append(": ").Append(effect.Summary);
            }
        }
    }
}
