using System.Text.Json;

namespace Lari.AI.Core.Evaluation.Domain;

/// <summary>One event of a run as the runs API replays it.</summary>
/// <param name="Type">The event type, for example <c>DelegationStarted</c>.</param>
/// <param name="RunId">The run the event belongs to.</param>
/// <param name="SourceRunId">The specialist run the event came from, when it is shown on the root run's stream.</param>
/// <param name="AgentName">The agent that produced the event.</param>
/// <param name="Sequence">The position in the run's stream.</param>
/// <param name="Data">The event payload; <see cref="JsonValueKind.Undefined"/> when it has none.</param>
public sealed record EvalEvent(string Type, string RunId, string? SourceRunId, string? AgentName, long Sequence, JsonElement Data)
{
    /// <summary>Reads a string property of the payload, or <c>null</c>.</summary>
    public string? Text(string name)
        => Data.ValueKind == JsonValueKind.Object && Data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Reads a boolean property of the payload; <c>false</c> when absent.</summary>
    public bool Flag(string name)
        => Data.ValueKind == JsonValueKind.Object && Data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>Reads a numeric property of the payload; <c>0</c> when absent.</summary>
    public decimal Number(string name)
        => Data.ValueKind == JsonValueKind.Object && Data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDecimal()
            : 0m;
}

/// <summary>A delegation the orchestrator started.</summary>
public sealed record EvalDelegation(string FromAgent, string TargetAgent, string Task, string? ChildRunId);

/// <summary>How a delegation ended. A question waiting for the user ends it once with <c>WaitingForInput</c> and again when the specialist finishes.</summary>
public sealed record EvalDelegationEnd(string TargetAgent, string Status, bool IsError, bool CutOff);

/// <summary>One question a specialist asked the user.</summary>
public sealed record EvalQuestion(string ToolCallId, IReadOnlyList<EvalQuestionItem> Items);

/// <summary>One of the questions in an <see cref="EvalQuestion"/>.</summary>
public sealed record EvalQuestionItem(string Header, string Text, IReadOnlyList<string> Options);

/// <summary>What the eval does when a specialist asks a question.</summary>
public abstract record EvalQuestionAction
{
    private EvalQuestionAction() { }

    /// <summary>Answers with the chosen option labels, one list per question.</summary>
    public sealed record Answer(IReadOnlyList<IReadOnlyList<string>> Selected) : EvalQuestionAction;

    /// <summary>Dismisses the question.</summary>
    public sealed record Dismiss : EvalQuestionAction;

    /// <summary>Sends a new message in the same conversation, which supersedes the open question.</summary>
    public sealed record Supersede(string Message) : EvalQuestionAction;
}

/// <summary>One message of an eval case.</summary>
/// <param name="Input">The user message.</param>
/// <param name="AllowsQuestions">Whether the client can answer a specialist's question.</param>
/// <param name="OnQuestion">Decides what to do when a specialist asks a question; a case that never expects one leaves it unset.</param>
public sealed record EvalStep(string Input, bool AllowsQuestions = true, Func<EvalQuestion, EvalQuestionAction>? OnQuestion = null);

/// <summary>One graded observation of a case.</summary>
/// <param name="Name">What was checked.</param>
/// <param name="Passed"><c>true</c> or <c>false</c>; <c>null</c> when a person or the judge must read the answer.</param>
/// <param name="Note">Evidence for the result.</param>
/// <param name="Rubric">For a check that needs reading: what a good answer looks like.</param>
public sealed record EvalCheck(string Name, bool? Passed, string Note, string? Rubric = null);

/// <summary>What a turn of a case produced, reduced to what the graders read.</summary>
public sealed record EvalTurn(
    string State,
    string RootRunId,
    string Input,
    IReadOnlyList<EvalEvent> Events,
    IReadOnlyList<EvalDelegation> Delegations,
    IReadOnlyList<EvalDelegationEnd> DelegationEnds,
    IReadOnlyList<EvalQuestion> Questions,
    int AnsweredQuestions,
    string Output,
    IReadOnlyList<string> Tools,
    decimal Cost)
{
    /// <summary>The names of the agents the orchestrator delegated to, in order.</summary>
    public IReadOnlyList<string> DelegatedTo => Delegations.Select(d => d.TargetAgent).ToList();
}

/// <summary>The result of one case in one round. <c>RunIds</c> holds the root run of each turn, so a result can be opened in the run trace.</summary>
public sealed record EvalCaseResult(
    string CaseId,
    int Round,
    IReadOnlyList<EvalCheck> Checks,
    decimal Cost,
    string? Error,
    IReadOnlyList<string> Answers,
    IReadOnlyList<string>? RunIds = null)
{
    /// <summary>How long the case took in seconds, grading included; <c>null</c> in reports written before it was measured.</summary>
    public double? DurationSeconds { get; init; }

    /// <summary>Input plus output tokens the runs of the case used, as their usage events report them; 0 in older reports.</summary>
    public long Tokens { get; init; }

    /// <summary>The part of <c>Cost</c> the judge spent, when a sweep judged the case.</summary>
    public decimal JudgeCost { get; init; }

    /// <summary>The checks that failed, plus the error as a failure when the case could not run.</summary>
    public IReadOnlyList<string> Failures => Checks.Where(c => c.Passed == false).Select(c => c.Name)
        .Concat(Error is null ? [] : ["error: " + Error]).ToList();
}

/// <summary>All the results of an eval run. <c>BudgetExceeded</c> says which budget stopped the run early; <c>null</c> when it ran to its end.</summary>
public sealed record EvalReport(int Rounds, IReadOnlyList<EvalCaseResult> Results, IReadOnlyList<string> Skipped, string? BudgetExceeded = null)
{
    /// <summary>Per case: how many times it ran, its mean cost and how many times each check failed.</summary>
    public IReadOnlyList<EvalCaseSummary> Summaries => Results.GroupBy(r => r.CaseId).Select(g => new EvalCaseSummary(
        g.Key,
        g.Count(),
        g.Average(r => r.Cost),
        g.SelectMany(r => r.Failures).GroupBy(f => f).ToDictionary(x => x.Key, x => x.Count()),
        g.Count(r => r.Failures.Count == 0))).ToList();

    /// <summary>What cases cut short by a cancellation had spent; they have no result.</summary>
    public decimal UnfinishedCost { get; init; }

    /// <summary>The total cost of the run.</summary>
    public decimal TotalCost => Results.Sum(r => r.Cost) + UnfinishedCost;

    /// <summary>True when at least one case ran and no check failed in any round. A report with no results is never clean, so a gate cannot pass on a run that checked nothing.</summary>
    public bool Clean => Results.Count > 0 && Results.All(r => r.Failures.Count == 0);
}

/// <summary>The per-case roll-up of an <see cref="EvalReport"/>. <c>Passed</c> is how many rounds had no failed check.</summary>
public sealed record EvalCaseSummary(string CaseId, int Runs, decimal MeanCost, IReadOnlyDictionary<string, int> FailureCounts, int Passed = 0)
{
    /// <summary>The share of rounds that passed.</summary>
    public double PassRate => Runs == 0 ? 0 : Math.Round((double)Passed / Runs, 4);

    /// <summary>The lower bound of the 95% Wilson interval of the pass rate.</summary>
    public double WilsonLow => EvalStatistics.Wilson(Passed, Runs).Low;

    /// <summary>The upper bound of the 95% Wilson interval of the pass rate.</summary>
    public double WilsonHigh => EvalStatistics.Wilson(Passed, Runs).High;

    /// <summary>Whether the case passed every round, none, or only some.</summary>
    public EvalStability Stability => EvalStatistics.Classify(Passed, Runs);

    /// <summary>How many rounds would narrow the interval enough to trust the pass rate.</summary>
    public int SuggestedRounds => EvalStatistics.SuggestedRounds(Passed, Runs);
}

/// <summary>An agent of the tenant as the eval sees it.</summary>
public sealed record EvalAgentInfo(string Name, bool Enabled, bool FirstLevel);

/// <summary>A message of a conversation's stored history.</summary>
public sealed record EvalHistory(int Status, string Text, string EventsText);

/// <summary>The judge's reading of an answer. <c>Cost</c> is what the judge call cost in USD, so it counts towards the budget of the run.</summary>
public sealed record EvalVerdict(bool Passed, string Reason, decimal Cost = 0m);
