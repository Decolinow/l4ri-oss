using System.Text.RegularExpressions;
using Lari.Samples.Common;
using Microsoft.Extensions.AI;

namespace Lari.Samples.AgentTeam;

/// <summary>
/// The scripted model of the example. One model serves every agent: a rule reads the marker (<c>[agent:billing]</c>) in the
/// system prompt of the agent that is asking, plus the number of tool results already in its conversation, and answers with
/// that agent's next step. The built-in orchestrator has no marker, so it takes the fallback script.
/// </summary>
public static partial class TeamScript
{
    /// <summary>The marker an agent's system prompt carries.</summary>
    public static string Marker(string agent) => $"[agent:{agent}]";

    /// <summary>Installs the rule on <paramref name="chat"/>.</summary>
    public static void Install(ScriptedChatClient chat) => chat.WhenRequest(Decide);

    /// <summary>The agent name in the system prompt of a recorded request, or <c>DefaultAgent</c> when it has no marker.</summary>
    public static string AgentOf(ScriptedRequest request)
    {
        var system = request.Messages.FirstOrDefault(m => m.Role == ChatRole.System)?.Text ?? string.Empty;
        var match = MarkerPattern().Match(system);
        return match.Success ? match.Groups[1].Value : "DefaultAgent";
    }

    private static ScriptStep? Decide(ScriptedRequest request)
    {
        var done = request.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Count();
        static ScriptStep Call(string tool, params (string Key, object Value)[] args)
            => ScriptStep.ToolCall(tool, args.ToDictionary(a => a.Key, a => (object?)a.Value));

        return AgentOf(request) switch
        {
            "DefaultAgent" => done == 0
                ? Call("delegate_to_triage", ("task", "Check invoice INV-7 and where parcel PARCEL-9 is."))
                : ScriptStep.Text("The team has answered."),
            "triage" => done switch
            {
                0 => Call("delegate_to_billing", ("task", "Refund invoice INV-7.")),
                1 => Call("delegate_to_shipping", ("task", "Where is parcel PARCEL-9?")),
                _ => ScriptStep.Text("Triage done: billing and shipping were asked.")
            },
            "billing" => done switch
            {
                0 => Call("get_invoice", ("invoiceId", "INV-7")),
                1 => Call("search_skills", ("query", "refund")),
                2 => Call("read_skill", ("key", "team.refund-policy")),
                3 => Call("issue_credit", ("invoiceId", "INV-7"), ("amount", "40.00")),
                4 => Call("delete_invoice", ("invoiceId", "INV-7")),
                _ => ScriptStep.Text("Billing done: a credit was issued; deleting an invoice was refused.")
            },
            "shipping" => done == 0
                ? Call("track_parcel", ("parcelId", "PARCEL-9"))
                : ScriptStep.Text("Shipping done: the parcel is in transit."),
            "researcher" => Researcher(request, done),
            "solo" => done == 0 ? Call("delegate_to_solo", ("task", "again")) : ScriptStep.Text("Solo done."),
            "loner" => done == 0 ? Call("delegate_to_billing", ("task", "not my target")) : ScriptStep.Text("Loner done."),
            "ping" => done == 0 ? Call("delegate_to_pong", ("task", "ping to pong")) : ScriptStep.Text("Ping done."),
            "pong" => done == 0 ? Call("delegate_to_ping", ("task", "pong back to ping")) : ScriptStep.Text("Pong done."),
            _ => null
        };
    }

    private static ScriptStep Researcher(ScriptedRequest request, int done)
    {
        static ScriptStep Call(string tool, params (string Key, object Value)[] args)
            => ScriptStep.ToolCall(tool, args.ToDictionary(a => a.Key, a => (object?)a.Value));

        // The parent holds the person's request; the copy holds only the task it was given.
        if (!request.Messages.Any(m => m.Role == ChatRole.User && m.Text == "go"))
        {
            if (request.Messages[^1].Text.StartsWith("Follow-up", StringComparison.Ordinal))
            {
                return ScriptStep.Text("Copy: already read, PARCEL-9 is in transit.");
            }

            return done == 0 ? Call("track_parcel", ("parcelId", "PARCEL-9")) : ScriptStep.Text("Copy: in transit.");
        }

        var results = request.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToList();
        return done switch
        {
            0 => Call("delegate_to_self", ("task", "Read where PARCEL-9 is."), ("effort", "low")),
            1 => Call(
                "continue_delegation",
                ("childRunId", ChildRunPattern().Match(results[0].Result?.ToString() ?? string.Empty).Groups[1].Value),
                ("message", "Say it again in one line.")),
            _ => ScriptStep.Text("Researcher done.")
        };
    }

    [GeneratedRegex(@"childRunId: ([0-9a-fA-F-]{36})")]
    private static partial Regex ChildRunPattern();

    [GeneratedRegex(@"\[agent:([a-z]+)\]")]
    private static partial Regex MarkerPattern();
}
