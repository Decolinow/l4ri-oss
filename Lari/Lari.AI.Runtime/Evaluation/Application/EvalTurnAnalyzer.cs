using System.Text.Json;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>Reduces the events of a run to the facts the graders read.</summary>
public static class EvalTurnAnalyzer
{
    /// <summary>The name the default orchestrator carries in events.</summary>
    public const string Orchestrator = "DefaultAgent";

    /// <summary>The state of a run: its terminal event, else waiting when a question has no answer yet, else running.</summary>
    public static string StateOf(IReadOnlyList<EvalEvent> events, string rootRunId)
    {
        var end = events.FirstOrDefault(e => e.RunId == rootRunId && e.Type is "RunCompleted" or "RunFailed" or "RunCancelled");
        if (end is not null)
        {
            return end.Type;
        }

        var answered = events.Where(e => e.Type == "UserQuestionAnswered").Select(e => e.Text("toolCallId")).ToHashSet();
        return events.Any(e => e.Type == "UserQuestionAsked" && !answered.Contains(e.Text("toolCallId"))) ? "WaitingForInput" : "Running";
    }

    /// <summary>Builds the turn the graders read.</summary>
    public static EvalTurn Build(string input, string rootRunId, string state, IReadOnlyList<EvalEvent> events)
    {
        var delegations = events
            .Where(e => e.Type == "DelegationStarted" && e.AgentName == Orchestrator)
            .Select(e => new EvalDelegation(Orchestrator, e.Text("targetAgentName") ?? "", e.Text("task") ?? "", e.Text("childRunId")))
            .ToList();
        var ends = events
            .Where(e => e.Type == "DelegationCompleted")
            .Select(e => new EvalDelegationEnd(e.Text("targetAgentName") ?? "", e.Text("status") ?? "", e.Flag("isError"), e.Flag("cutOff")))
            .ToList();
        var output = events.FirstOrDefault(e => e.Type == "RunCompleted" && e.RunId == rootRunId)?.Text("output") ?? "";
        var tools = events.Where(e => e.Type == "ToolCallStarted")
            .Select(e => e.Text("toolName") ?? e.Text("name") ?? "?").Distinct().ToList();
        var cost = events.Where(e => e.Type == "UsageRecorded").Sum(e => e.Number("estimatedCost"));
        var questions = events.Where(e => e.Type == "UserQuestionAsked").Select(ParseQuestion).ToList();
        var answered = events.Count(e => e.Type == "UserQuestionAnswered");

        return new EvalTurn(state, rootRunId, input, events, delegations, ends, questions, answered, output, tools, cost);
    }

    /// <summary>Reads the question of a <c>UserQuestionAsked</c> event.</summary>
    public static EvalQuestion ParseQuestion(EvalEvent asked)
    {
        var items = new List<EvalQuestionItem>();
        if (asked.Data.ValueKind == JsonValueKind.Object
            && asked.Data.TryGetProperty("questions", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var q in list.EnumerateArray())
            {
                var options = new List<string>();
                if (q.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var option in opts.EnumerateArray())
                    {
                        var label = option.ValueKind == JsonValueKind.String
                            ? option.GetString()
                            : option.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                        if (label is not null)
                        {
                            options.Add(label);
                        }
                    }
                }

                items.Add(new EvalQuestionItem(Read(q, "header"), Read(q, "question"), options));
            }
        }

        return new EvalQuestion(asked.Text("toolCallId") ?? "", items);

        static string Read(JsonElement element, string name)
            => element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }
}
