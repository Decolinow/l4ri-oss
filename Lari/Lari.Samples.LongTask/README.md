# Long task as a work plan

A scripted planner splits a goal into three tasks, a person's approval starts the plan, the process "dies" during the second task and a
new one finishes it from the stored plan. No key, no network, no container; only the [benchmark](#benchmark) has a paid mode. See
[work plans](../../docs/runtime/plans.md).

## Run it

```bash
dotnet run --project Lari/Lari.Samples.LongTask
```

`--json` prints one JSON object instead of the text.

## Expected output

The plan is `AwaitingApproval` after planning and `Completed` at the end. `Research` and `Review` use one run each; `Draft` uses two,
because its first run was lost with the process, and still one attempt.

## Benchmark

`PlanBenchmarkSuite` holds eight long tasks. The `bench` command runs each one twice, in a fresh in-memory host: as one run of one
agent (`SingleAgentEvalDriver`) and as a work plan (`PlanEvalDriver`), with the same synthetic data and tools (`BenchmarkData`), the
same worker model, the same cap per case and the same judge. It reports success, cost (planner, agents and reviewer) and time per case
and per arm. A case succeeds when its run completes, the judge accepts it and its answer mentions the identifiers of the data.

It calls paid models and sends the synthetic data to Anthropic. Enter the key with the secure prompt of
[live provider tests](../../docs/operations/live-provider-tests.md), then:

```powershell
$env:LARI_SAMPLE_MODE = 'real'
$env:LARI_SAMPLE_CONFIRM_COST = '1'
dotnet run --project Lari/Lari.Samples.LongTask -- bench --max-cost 25
```

Options: `--max-case-cost` (default 4 USD, per case and arm), `--model` (worker and judge, default `claude-sonnet-5-5`; the planner
and the reviewer use the plan defaults), `--rounds`, `--cases` (comma separated ids) and `--json`.

`--max-cost` is required and hard: before every model call the worst it can cost (the request counted at two characters per token,
plus the whole output limit) is held, and a call that does not fit is refused. A measurement that runs out stops and compares only
the cases both arms ran. A full round is estimated, not measured, at 5 to 15 USD.

## Extension points

Replace the in-memory stores with `AddLariPlanMongoStores()` or `AddLariPlanPostgresStores()`, and give the host a real `IChatClient`.
