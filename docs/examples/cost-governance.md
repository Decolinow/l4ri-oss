← [Examples](index.md) · [Documentation home](../README.md)

# Usage analytics and cost governance

`Lari.Samples.CostGovernance` shows what the [billing and pricing](../core/billing-and-pricing.md) contracts produce when you put numbers through them: which model cost what, what supporting calls and embeddings added beside the chat completions, what a call with no token counts looks like, how a failed run with partial usage is counted, and how a budget behaves. It runs offline against a price table of fictional models and is for a reader who wants to see the figures before wiring a provider.

## What it shows

- **Pricing.** A price table (input, output, cache read and cache write per 1M tokens, one model with a long-context tier) served as an `IPricingProvider`, and an embedding price from `EmbeddingPricing:Overrides`. A model that is not in the table has no price: its calls are recorded as unpriced, never as zero.
- **The usage ledger and the report.** Thirty chat sessions (three users, two agents, ten days) and fourteen further ledger rows: supporting calls (query expansion, reranking) through `IModelCallUsageRecorder`, an embedding batch, a rerank whose provider reported no token counts (`UsageUnavailable`) and a failed run with partial usage (`IsPartial`). `IUsageAnalyticsService.GetReportAsync` is printed as daily buckets, by agent, by user, by model, the supporting rows by purpose, and by execution (executor, provider and model).
- **The attribution rule.** The ledger is the fact: every chat completion is a ledger row with its cost frozen on it, and the report is built from those rows (the sessions only give the count of sessions created). A later price change does not move a recorded cost.
- **Budgets.** A tenant currency budget that alerts and then refuses, and a monthly per-user token budget whose run emits `BudgetAlert` and then `BudgetExceeded`, refused before any model call ([Administration: budgets](../administration/index.md#budgets)).
- **A what-if.** Changing one price in the table changes the cost and not the tokens: the ledger keeps tokens and the calculator prices them.

## Architecture

```mermaid
flowchart LR
    W["Scripted workload"] --> L["Usage ledger and sessions"]
    SUP["Supporting calls (HyDE, rerank, entities)"] --> L
    EMB["Embedding usage"] --> L
    L --> AN["IUsageAnalyticsService report"]
    PR["Pricing tables"] --> AN
    L --> BG["Budgets (alert, refuse)"]
```

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Core` | `ModelPricing`, `EmbeddingUsageRecord`, `LariBudget`, `UsageAnalyticsReport` and the ports. |
| `Lari.AI.Runtime` | `DefaultCostCalculator`, `BudgetService`, the in-memory session and ledger stores, the analytics service and the agent runtime. |
| `Lari.AI.Providers.OpenRouter` | The chat client of real mode only. |
| `Lari.Samples.Common` (not a package) | `AddLariSampleHost`, `ScriptedChatClient`, `SampleConsole`. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else.

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.CostGovernance
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.CostGovernance
```

`--json` prints a short summary as one JSON object. The run takes about six seconds.

## Expected output

The full output, with every table, is in the [project README](../../Lari/Lari.Samples.CostGovernance/README.md#expected-output-offline). The smoke test asserts, among others:

```text
Sessions 30, tokens 132700, cost 0.360360 USD.
From the table: chat completions cost 0.350280 (93950 tokens), supporting calls and embeddings 0.010080 (38750 tokens).
Report total 0.360360, expected 0.360360; equal to the cent: True; tokens equal: True.
The run that crossed the limit: BudgetAlert, BudgetExceeded (the alert comes first).
Sessions: cost 0.350280 -> 0.323720 (delta -0.026560), tokens 93950 -> 93950.
```

## How the offline run is built

- **Price check.** The sample computes the expected cost of every usage by plain arithmetic on the table (`PriceTable.ExpectedCost`, written independently of `ICostCalculator`) and compares it with what the library produced: the chat costs come from `DefaultCostCalculator`, the supporting costs from the pricing and embedding pricing services, and the ledger rows carry them, so the report adds them.
- **History.** The runtime stamps ledger rows with the system clock, so an injected clock cannot make ten days of history. The nine earlier days are written straight to the session and ledger stores with their own timestamps (costs from the real calculator); today's supporting calls go through `IModelCallUsageRecorder`. Days are printed as `D-9` to `D-0`.
- **Budgets.** The currency budget is read with `IBudgetService.GetStatusAsync` and refused with `ValidateAccessAsync`; the token budget runs the real agent runtime with a scripted model.

## Notes and library findings

- **The report is built from the ledger.** `TotalTokens` and `TotalCost` are the sum of the ledger rows (chat completions, supporting calls, embeddings, the standalone failed run) plus the generation cost; the partial-usage run is in the totals as a lower bound and in `ByExecution` and `ByModel`. A session adds only to `SessionCount`.
- **Unknown cost is visible in the ledger, not in the summaries.** The row of a call with no token counts keeps `UsageUnavailable` with no cost; the summaries only count it (`UnavailableCalls`) and add no tokens or cost.
- **Usage written outside the runtime needs the budget cache dropped.** `BudgetService` keeps a usage snapshot per tenant for five seconds and reads only the ledger and the generation rows (never sessions); a host that writes ledger rows itself calls `BudgetService.InvalidateUsage(tenantId)` (a public method of the concrete class, not of `IBudgetService`) before the next check, or the budget does not see them.
- **The alert and the refusal can be in one run.** The runtime emits `BudgetAlert` at the start of a run when usage is at the threshold, and refuses with `BudgetExceeded` when the estimated tokens of the run no longer fit under the limit. The run that crosses the limit therefore shows both events, in that order, and after it ends with a `LariException` of category `BudgetExceeded` that a consumer of `RunAsync` must catch. The refused run made no model call.
- **Pricing follows the provider name of the call.** The runtime prices a model under the provider name of its chat client. The sample prices its seeded usage with the calculator directly; in real mode the `provider` of your table must match that name.

## Real mode

Opt in with `LARI_SAMPLE_MODE=real` and `LARI_SAMPLE_CONFIRM_COST=1`; variables, cost and data handling are in the [project README](../../Lari/Lari.Samples.CostGovernance/README.md#real-mode). It is code and documentation only here, not run.

## Extension points

- Replace the table with your own (`LARI_SAMPLE_PRICING_FILE` in real mode, or a custom `IPricingProvider`).
- Replace the in-memory stores with durable ones ([Persistence](../persistence/index.md)).
- Add `Workload` rows to try your own scenarios, or add a budget scoped to an agent.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| Costs are unknown in real mode | The `provider` of your price table does not match the provider name of the model's chat client. |
| A budget does not react to usage you wrote yourself | Call `BudgetService.InvalidateUsage` for the tenant before the check. |
| A run ends with a `LariException` | That is the refusal of an exceeded budget; catch it after the `BudgetExceeded` event. |

## Related documentation

[Billing and pricing](../core/billing-and-pricing.md), [Administration: budgets](../administration/index.md#budgets), [Observability](../observability/index.md), [sample template](sample-template.md).
