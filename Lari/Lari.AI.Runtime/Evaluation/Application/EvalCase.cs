using System.Text.RegularExpressions;
using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Core.Evaluation.Ports;

namespace Lari.AI.Runtime.Evaluation.Application;

/// <summary>What happened to the run that a new message superseded.</summary>
public sealed record EvalSuperseded(string State, string? CancelReason);

/// <summary>Everything a case grader reads. A case never names an agent: it asks for the first-level agent of a domain.</summary>
public sealed class EvalCaseContext
{
    private static readonly Regex Plumbing = new(
        @"delegate_to|childRunId|toolu_|\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", RegexOptions.Compiled);

    private readonly IReadOnlyList<EvalAgentInfo> _agents;
    private readonly Regex _names;

    internal EvalCaseContext(IReadOnlyList<EvalAgentInfo> agents, string fixtureAgent, IEvalRunDriver driver)
    {
        _agents = agents;
        FixtureAgent = fixtureAgent;
        Driver = driver;
        var names = agents.Where(a => a.Name != EvalTurnAnalyzer.Orchestrator).Select(a => Regex.Escape(a.Name)).ToList();
        _names = names.Count == 0 ? new Regex("$^") : new Regex("(" + string.Join('|', names) + ")");
    }

    /// <summary>The checks the grader fills.</summary>
    public EvalCheckList Checks { get; } = new();

    /// <summary>The turns of the case, in order.</summary>
    public IReadOnlyList<EvalTurn> Turns { get; internal set; } = [];

    /// <summary>The conversation the case used.</summary>
    public string? SessionId { get; internal set; }

    /// <summary>True when a run paused to wait for the user.</summary>
    public bool SawWaiting { get; internal set; }

    /// <summary>The status the new message got while a question was open.</summary>
    public int? SupersedeStatus { get; internal set; }

    /// <summary>What happened to the superseded run.</summary>
    public EvalSuperseded? Superseded { get; internal set; }

    /// <summary>The throw-away specialist the question cases use.</summary>
    public string FixtureAgent { get; }

    /// <summary>The driver, for graders that read the stored history.</summary>
    public IEvalRunDriver Driver { get; }

    /// <summary>What the judge calls of this case cost in USD.</summary>
    internal decimal JudgeCost { get; set; }

    /// <summary>The cancellation of the run.</summary>
    public CancellationToken CancellationToken { get; internal set; }

    /// <summary>The name of the enabled first-level agent whose name contains the keyword, or <c>null</c>.</summary>
    public string? Agent(string keyword)
        => _agents.FirstOrDefault(a => a.Enabled && a.FirstLevel && a.Name != EvalTurnAnalyzer.Orchestrator && a.Name.Contains(keyword, StringComparison.Ordinal))?.Name;

    /// <summary>The first internal name, tool name or identifier found in a reply, or an empty string. Names in <paramref name="allowed"/> do not count.</summary>
    public string Leaked(string text, params string[] allowed)
    {
        var match = _names.Match(text);
        if (match.Success && !allowed.Contains(match.Value, StringComparer.OrdinalIgnoreCase))
        {
            return match.Value;
        }

        var plumbing = Plumbing.Match(text);
        return plumbing.Success ? plumbing.Value : "";
    }
}

/// <summary>One evaluated scenario: the messages to send and the grader that reads what came back.</summary>
/// <param name="Id">Stable identifier.</param>
/// <param name="Description">What the case proves.</param>
/// <param name="Steps">The messages, sent in one conversation.</param>
/// <param name="Grade">Fills <see cref="EvalCaseContext.Checks"/> from the turns.</param>
/// <param name="Needs">Keywords of first-level agents the tenant must have; the case is skipped when one is missing.</param>
/// <param name="UsesFixtureAgent">True when the case needs the throw-away specialist that asks questions.</param>
public sealed record EvalCase(
    string Id,
    string Description,
    IReadOnlyList<EvalStep> Steps,
    Func<EvalCaseContext, Task> Grade,
    IReadOnlyList<string>? Needs = null,
    bool UsesFixtureAgent = false);
