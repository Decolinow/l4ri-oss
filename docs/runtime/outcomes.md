← [Runtime](index.md)

# Outcomes: work until it passes

An agent with an `Outcome` has each final answer scored by a separate reviewer call. An answer that does not pass goes back to
the agent with the reviewer's notes, and the agent writes it again. It is off unless `AgentDefinition.Outcome` is set.

```csharp
var writer = AgentDefinitions.CreateDefault("Writer", "Writes posts.", "You write short posts.") with
{
    Outcome = new AgentOutcome(
    [
        new OutcomeCriterion("Hook", "The first line makes a person stop."),
        new OutcomeCriterion("Facts", "Every claim is in the task."),
        new OutcomeCriterion("Call to action", "Ends with one clear action.")
    ], MaxAttempts: 3, MaxCostUsd: 0.50m)
};
```

| Setting | Default | Meaning |
| --- | --- | --- |
| `Criteria` | required | 1 to 10 criteria; 5 to 10 work best |
| `MaxAttempts` | 3 | answers reviewed, the first included (1 to 5); 1 scores without revising |
| `PassScore` | 8 | lowest average, on a 1 to 10 scale |
| `MinCriterionScore` | 5 | lowest score of any single criterion |
| `ChatClientName`, `ModelId` | the agent's | the reviewer; use the agent's model or a more capable one |
| `MaxCostUsd` | none | stops revising once the reviews and revisions have cost this much |

A revision is one more model iteration, so `MaxIterations`, the run duration, `MaxRunCostUsd` and budgets apply too.

## What you see

Each review publishes `OutcomeEvaluated` (attempt, passed, average, score and reason per criterion) and a `UsageRecorded` event
for the reviewer call, which is also written to the usage ledger. When the loop stops without a pass the run still completes
with the answer that scored best, and `stopped` on the event says why: `max_attempts`, `cost_limit`, `run_limit`, `budget`,
`evaluator_failed` or `invalid_outcome`.

## Limits

- Answers that did not pass are streamed and stay in the conversation; `RunCompleted` carries the passed one, or the best scored. A host that must
  show only accepted work reads `OutcomeEvaluated` before showing text.
- Native model loop only: CLI agents and the deterministic loop are not reviewed, nor is the closing summary of a run that hit a limit.
- The agent editor (Model settings, "Quality review") and the `outcome` member of `POST`/`PUT api/admin/agents` set the
  criteria, attempts, pass score and cost limit; `clearOutcome` turns it off. The reviewer model is API or code only.
- To replace the reviewer, register an `IOutcomeEvaluator`.

Offline example: `dotnet run --project Lari/Lari.Samples.OutcomeReview`.
