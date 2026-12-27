using System.Globalization;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Plans.Domain;

namespace Lari.AI.Runtime.Plans.Tools;

// The short, stable text the plan tools answer with.
internal static class PlanToolText
{
    /// <summary>The longest answer of plan_read and plan_list_agents.</summary>
    public const int MaxCharacters = 6000;

    // Room kept for the line that says what was left out.
    private const int NoticeRoom = 200;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Serialize(object value) => JsonSerializer.Serialize(value, Json);

    public static string Error(string code, string message) => Serialize(new { error = code, message });

    public static string Problems(string code, IReadOnlyList<PlanProblem> problems)
        => Serialize(new
        {
            error = code,
            problems = problems.Take(30).Select(p => new { taskId = p.TaskId, code = p.Code, message = Clip(p.Message, 300) }),
            more = problems.Count > 30 ? problems.Count - 30 : (int?)null
        });

    public static readonly string NotFound = Error("not_found", "No plan or task with that id is available to this run.");

    public static string Clip(string? text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? string.Empty;
        var cut = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..cut] + "…";
    }

    private static string Line(string? text, int max) => Clip(string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), max);

    private static string Usd(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static void Header(StringBuilder text, WorkPlan plan)
    {
        text.Append("Plan ").Append(plan.Id).Append(" (version ").Append(plan.Version).Append("): ").Append(Line(plan.Title, 120)).Append('\n');
        text.Append("Status: ").Append(plan.Status);
        if (plan.PausedReason is { } reason) text.Append(" (").Append(reason).Append(')');
        text.Append('\n').Append("Goal: ").Append(Line(plan.Goal, 600)).Append('\n');
        text.Append("Spent ").Append(Usd(plan.SpentUsd)).Append(" of ").Append(Usd(plan.Limits.MaxPlanCostUsd))
            .Append(" USD (estimated ").Append(Usd(plan.EstimatedUsd)).Append("); parallel tasks ").Append(plan.Limits.MaxParallelTasks)
            .Append("; replans ").Append(plan.ReplanCount).Append(" of ").Append(plan.Limits.MaxReplans).Append('\n');
    }

    public static string Overview(WorkPlan plan)
    {
        var text = new StringBuilder();
        Header(text, plan);
        text.Append("Tasks (").Append(plan.Tasks.Count).Append("):\n");
        var shown = 0;
        foreach (var task in plan.Tasks)
        {
            var line = new StringBuilder().Append("- ").Append(task.Id).Append(" [").Append(task.Status).Append("] ").Append(Line(task.Title, 80));
            if (task.DependsOn.Count > 0) line.Append(" (after ").Append(Clip(string.Join(", ", task.DependsOn), 80)).Append(')');
            if (task.Outputs is { } outputs) line.Append("\n  output: ").Append(Line(outputs.Summary, 200));
            line.Append('\n');
            if (text.Length + line.Length > MaxCharacters - NoticeRoom) break;
            text.Append(line);
            shown++;
        }

        if (shown < plan.Tasks.Count)
        {
            text.Append("[cut: ").Append(shown).Append(" of ").Append(plan.Tasks.Count)
                .Append(" tasks shown. Call plan_read with a taskId to read one task.]");
        }

        return text.ToString().TrimEnd('\n');
    }

    public static string Detail(WorkPlan plan, PlanTask task)
    {
        var text = new StringBuilder();
        Header(text, plan);
        text.Append("Task ").Append(task.Id).Append(" [").Append(task.Status).Append("]: ").Append(Line(task.Title, 120)).Append('\n');
        if (task.DependsOn.Count > 0) text.Append("After: ").Append(string.Join(", ", task.DependsOn)).Append('\n');
        text.Append("Instructions: ").Append(Clip(task.Instructions, 1800)).Append('\n');
        text.Append("Done when:\n");
        foreach (var check in task.DoneWhen)
        {
            text.Append("- ").Append(check.Kind).Append(": ").Append(Line(check.Description, 200));
            if (check.Criteria.Count > 0) text.Append(" [").Append(Line(string.Join("; ", check.Criteria.Select(c => c.Name)), 200)).Append(']');
            text.Append('\n');
        }

        if (task.Outputs is { } outputs)
        {
            text.Append("Output: ").Append(Clip(outputs.Summary, 1200)).Append('\n');
            foreach (var artifact in outputs.Artifacts.Take(10))
            {
                text.Append("- ").Append(artifact.Kind).Append(' ').Append(Line(artifact.Id, 100)).Append(' ').Append(Line(artifact.Name, 80)).Append('\n');
            }
        }

        if (task.Attempts.Count > 0 && task.Attempts.LastOrDefault(a => a.VerdictReasons.Count > 0) is { } checkedAttempt)
        {
            text.Append("Last check: ").Append(checkedAttempt.Verdict).Append('\n');
            foreach (var verdict in checkedAttempt.VerdictReasons.Where(v => !v.Passed).Take(5))
            {
                text.Append("- ").Append(Line(verdict.Criterion, 80)).Append(": ").Append(Line(verdict.Reason, 250)).Append('\n');
            }
        }

        if (task.EffectsDone.Count > 0)
        {
            text.Append("Already done, do not repeat:\n");
            foreach (var effect in task.EffectsDone.TakeLast(10))
            {
                text.Append("- ").Append(effect.ToolName).Append(": ").Append(Line(effect.Summary, 150)).Append('\n');
            }
        }

        if (task.Notes.Count > 0)
        {
            // Newest first, so a cut drops the oldest.
            text.Append("Notes (newest first):\n");
            foreach (var note in task.Notes.Reverse()) text.Append("- ").Append(Line(note.Text, PlanConstants.MaxNoteLength)).Append('\n');
        }

        var result = text.ToString().TrimEnd('\n');
        return result.Length <= MaxCharacters
            ? result
            : Clip(result, MaxCharacters - NoticeRoom) + "\n[cut: this task has more text than one answer holds.]";
    }
}
