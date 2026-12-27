using Lari.AI.Core.Evaluation.Domain;
using Lari.AI.Runtime.Evaluation.Application;

namespace Lari.Samples.LongTask;

/// <summary>
/// The fixed set of eight long tasks that compares a work plan with a single agent on the same models. Run it with
/// <see cref="EvalRunner"/>, once with a driver that runs the goal as one agent run and once with <see cref="PlanEvalDriver"/>, in a
/// disposable environment whose agents have the documents, records and contracts the goals name. A judge reads the rubric checks.
/// </summary>
public static class PlanBenchmarkSuite
{
    /// <summary>The eight cases.</summary>
    public static IReadOnlyList<EvalCase> Cases { get; } =
    [
        Case("editorial-week", "Weekly editorial plan with five posts.",
            "Make next week's editorial plan and write its 5 posts. Each post must pass the brand review.",
            "The plan covers the week and has exactly 5 finished posts, each with one clear message and one action."),
        Case("month-close", "Month closing with reconciliation.",
            "Close last month: reconcile the bank statement with the ledger and write the closing report.",
            "Every statement line is matched or listed as a difference with its amount, and the report totals agree."),
        Case("crm-duplicates", "CRM duplicate clean-up.",
            "Find the duplicated contacts in the CRM, merge them and report what was merged.",
            "The report lists each merged group and the evidence, and names the doubtful ones left for a person."),
        Case("report-20-documents", "Report from twenty documents.",
            "Read the 20 project documents and write one report with the decisions, risks and open points.",
            "The report uses all 20 documents, cites where each point comes from and states no unsupported fact."),
        Case("video-script", "Script, narration and captions of a video.",
            "Produce a one minute video about the product: script, narration audio and captions. Use the gpu resource for media.",
            "A script, a narration file and captions are delivered and say the same thing."),
        Case("trend-research", "Trend research with ten sources.",
            "Research this quarter's trends of our market with at least 10 sources and summarise them.",
            "At least 10 distinct sources are cited and each trend is tied to a source."),
        Case("contract-review", "Review of fifteen contracts.",
            "Review the 15 supplier contracts for renewal dates, penalties and clauses that need a lawyer.",
            "All 15 contracts appear with renewal date and penalty, or are said to have none, and risky clauses are quoted."),
        Case("record-migration", "Migration of fifty records.",
            "Migrate the 50 customer records to the new format and report the ones that could not be migrated.",
            "Migrated plus rejected equals 50, no record is migrated twice and every rejection has a reason.")
    ];

    /// <summary>
    /// Options of a measurement: one case at a time, long runs allowed, and no new case once <paramref name="maxCostUsd"/> is reached.
    /// A plan has its own cost limit, so set both.
    /// </summary>
    public static EvalRunOptions Options(decimal maxCostUsd, int rounds = 1) => new()
    {
        Rounds = rounds,
        Concurrency = 1,
        MaxCostUsd = maxCostUsd,
        RunTimeout = TimeSpan.FromHours(2)
    };

    private static EvalCase Case(string id, string description, string goal, string rubric)
        => new(id, description, [new EvalStep(goal, AllowsQuestions: false)], context =>
        {
            var turn = context.Turns[^1];
            context.Checks.Check("completed", turn.State == "RunCompleted", turn.State);
            context.Checks.Read("goal-met", rubric);
            return Task.CompletedTask;
        });
}
