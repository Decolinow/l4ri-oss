# Evaluation engine

The runtime ships the parts of an agent evaluation that do not depend on a product: the contracts, the graders and the store. A host
supplies the cases and the way to reach its own runs API.

## Contracts (`Lari.AI.Core.Evaluation`)

| Type | Role |
| --- | --- |
| `IEvalRunDriver` | Starts runs and reads their events the way a client does, so an evaluation meets the same authorization and limits as a user. |
| `IEvalJudge`, `IEvalJudgeFactory` | Read an answer against a rubric. With no judge the check stays open for a person. |
| `IEvalStore` | Keeps runs, ratings of answers and the cases promoted from them, per tenant. |
| `EvalRunRecord`, `EvalReport` | A run and its results: one result per case and round, each with named checks. |
| `EvalFeedback`, `EvalCandidate` | A person's rating of an answer, and a case an administrator promoted from a negative rating. |
| `EvalDashboard` | The quality picture of a period: pass rate by version and case, flaky cases, failures, ratings and cost. |

## Engine (`Lari.AI.Runtime.Evaluation`)

- `EvalRunner` runs cases in rounds with a bounded concurrency, replays each run's events and hands them to the case's grader.
- `EvalTurnAnalyzer` and `EvalText` reduce events and text to what graders read: who was delegated to, which tools ran, the cost, the language.
- `EvalJobService` runs one job at a time per tenant in the background and saves it to the store when it starts and when it ends.
- `EvalDashboardBuilder` computes the dashboard from stored runs and ratings, with no clock and no I/O.
- `EvalStatistics` and `EvalCaseSummary` rate each case across the rounds: pass rate, 95% Wilson interval, `Stable`, `Unstable` or `Broken`, and how many rounds would narrow the interval (at most 0.3 wide).
- `EvalRunOptions.MaxCostUsd` and `MaxMinutes` limit a run. No case starts once a limit is reached; the report keeps the cases that ran and names the limit in `BudgetExceeded`, and the job ends as `EvalJobState.BudgetExceeded`. `EvalBudget.Estimate` predicts the cost of a run from an earlier report.
- `EvalRunOptions.Validate()` refuses a run that cannot work before anything starts: rounds outside 1 to 100, concurrency outside 1 to 32, a cost or time limit that is not positive. `EvalJobService.Start` calls it, so a bad request throws `ArgumentException` instead of producing an empty report.
- The cost of a judge call (`EvalVerdict.Cost`) is added to the cost of the case, so it counts towards `MaxCostUsd`. A judge that throws leaves its check open with the note `judge failed: <exception type>` and does not fail the case; cancelling still cancels. A run can overshoot `MaxCostUsd` by at most the cost of the cases already running, because no case starts once the limit is reached.
- `EvalRunOptions.MaxAnswerCharacters` (default 8000) clips each answer kept in the report, so a report stays small enough to store. A fixture agent that cannot be deleted at the end does not throw the report away: the report names it under `Skipped`.
- `EvalReport.Clean` is `false` for a report with no results, so a gate cannot pass on a run that checked nothing.
- `EvalRunner.RunAsync` takes a progress callback and `EvalJob.Progress` holds the latest `EvalProgress` (cases finished of the total, cost so far, cases running now). Cancelling a job stops it at the next poll, not at the end of the round.
- `EvalReportComparer.Compare` sets two reports side by side, case by case: `Improved`, `Regressed`, `Unchanged`, `New` or `Removed`, and whether the mean cost grew by half again. `EvalRegression.Evaluate` answers whether a run regressed against a baseline (a pass rate that fell by more than `MaxPassRateDrop`, 0.25 by default); a case the run never reached is `MissingCases`, not a regression. Set `EvalRunOptions.Baseline` and the job ends as `EvalJobState.Regressed` when a case got worse.
- `EvalRetry.FailedCaseIds`, `UnfinishedCaseIds` and `CasesToRepeat` pick the cases to run again; `EvalRunOptions.ResumedFromRunId` and `Metadata` (for example `promptHash` and `model`) are kept in `EvalRunRecord`, so the follow-up report stays linked to the first. `EvalPromptHash.Compute` gives a stable hash of a set of prompts.
- `EvalJudgeCalibrator.CalibrateAsync` measures a judge against examples a person labelled: agreement, Cohen's kappa (`EvalStatistics.CohenKappa`), the examples where they differ, the cost, and with `repeats` up to 5 a majority verdict (a tie fails) and the examples whose repeats disagree. It stops once its cost limit is reached. Name the rubric version in the call so the result says which rubric it measured.
- `EvalAuditEntry.From(run)` is what an audit trail should keep of a run: who started it, the suite, rounds, cases that ran, failures, cost and limit hit. It never holds an input, an answer, a check note or the text of an error (only the error type).
- `EvalReportPaging.Page` cuts a report into pages of results (default 50, at most 200), optionally only the failed ones or one case, with `Total`, `HasMore` and `NextSkip`; use it so an API never sends every answer of every round at once. Answers in a report are clipped at `MaxAnswerCharacters` and never mid-word, and an export clips each answer again at 4,000 characters, after masking.
- `EvalCaseImporter` reads cases written as data (a JSON document of messages and checks) and refuses the whole document with one reason per problem when a case is invalid or a limit is exceeded; a host maps that to a 400.
- `EvalMasker` and `EvalReportExporter` render a stored run as JSON or Markdown. Only failed rounds carry a transcript, and every text taken from a conversation (e-mail addresses, phone numbers, CPF and CNPJ, card numbers, bearer tokens) is masked first.
- Telemetry: the metrics `lari.evals.jobs`, `lari.evals.case.duration` and `lari.evals.cost`, all labelled `eval="true"`, and a `lari.eval.case` span per case; see the [observability guide](../observability/index.md).
- `InMemoryEvalStore` is the default store; a host that keeps the data registers its own `IEvalStore`.

Register with `services.AddLariEvaluation()`. The framework names no provider: the model of the throw-away fixture agent is a setting of the host.

## Sweeping model, effort and prompt

`EvalRunner.RunMatrixAsync` runs the same cases once per `EvalMatrixCell` (model, effort, prompt variant) in `EvalRunOptions.Matrix`.

- The host implements `IEvalVariantProvider`: for each cell it makes a throw-away copy of the agent with that model, effort and prompt,
  and returns an `IEvalRunDriver` that targets the copy. Disposing the variant deletes the copy. The stored agent is never edited, and
  effort names are passed through as the host's provider spells them.
- After `Rounds`, a case gets the rounds its stability suggests, up to `MaxMatrixRounds` (default 12). A case with a check nobody judged
  gets no extra rounds.
- The judge reads only the rubric, the message and the answer, in an order shuffled across cells by `JudgeSeed`, so it is blind to the cell.
- `MaxCostUsd` and `MaxMinutes` cover the whole sweep, judge included.
- Per cell the report gives runs, passed runs (no failed and no open check), score (mean share of checks passed), 95% Wilson interval,
  cost per completed task (agent spend, failures included, judge excluded), median time and tokens. `EvalReportExporter.MatrixToMarkdown` and
  `MatrixToJson` render the table; `cell.Report` is an ordinary `EvalReport`, so `EvalReportComparer` compares two cells.

```csharp
var options = new EvalRunOptions
{
    Rounds = 3,
    Matrix = [new("claude-sonnet-5-5", "low"), new("claude-sonnet-5-5", "medium"), new("claude-opus-5-5", "low")],
};
var report = await new EvalRunner(driver, judge).RunMatrixAsync(cases, options, variants, cancellationToken);
Console.Write(EvalReportExporter.MatrixToMarkdown(report));
```

`EvalJobService.StartMatrix` runs a sweep as a job (one job per tenant, cancellable, saved to the store): the record carries `Matrix`
instead of `Report`, and `EvalReportExporter.ToJson`/`ToMarkdown` include the table. It takes no `Baseline`, and `Progress` is that of
the cell now running. 

`EvalSweepEstimate.From` says what a sweep is expected to cost from earlier runs, before it starts. To resume a sweep that a
budget or a cancel stopped, set `EvalRunOptions.Resume` to its report (and `ResumedFromRunId`): judged runs without errors are
kept and only what is missing runs; the cost budget counts only the new spend.

A host that registers `IEvalSweepHost` (its cases, variant provider, judge and the permission it already asks to run
evaluations) exposes the routes `POST api/lari/evals/sweeps` (with `resumeRunId` to resume), `POST api/lari/evals/sweeps/estimate`,
`GET api/lari/evals/sweeps/{id}` and `POST api/lari/evals/sweeps/{id}/cancel`. Without it they answer 404. A custom
`IEvalStore` must keep the new `Matrix` field. A sweep cannot be resumed from a stopped one.

