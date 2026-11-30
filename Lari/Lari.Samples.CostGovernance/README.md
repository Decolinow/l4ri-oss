# Lari.Samples.CostGovernance

A usage, cost and budget walk-through with real numbers and no account: a price table of fictional models, a scripted workload of three users and two agents over ten days, the usage analytics report as tables, budgets that alert and refuse, and a what-if that changes a price. The full guide is [docs/examples/cost-governance.md](../../docs/examples/cost-governance.md).

## Architecture

```mermaid
flowchart LR
    W["Scripted workload"] --> L["Usage ledger and sessions created"]
    SUP["Supporting calls (HyDE, rerank, entities)"] --> L
    EMB["Embedding usage"] --> L
    L --> AN["IUsageAnalyticsService report"]
    PR["Pricing tables (data/pricing.json)"] --> AN
    L --> BG["Budgets (alert, refuse)"]
```

## Packages used

`Lari.AI.Core` (pricing, ledger, budget and analytics contracts), `Lari.AI.Runtime` (the calculators, the budget service, the in-memory stores and the agent runtime), `Lari.AI.Providers.OpenRouter` (real mode only) and the shared `Lari.Samples.Common` (`AddLariSampleHost`, `ScriptedChatClient`, `SampleConsole`).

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

## Expected output (offline)

```text
LARI sample: Usage analytics and cost governance
Mode: offline

== Step 1: Register pricing
Model         Input/1M  Output/1M  CacheRead/1M  CacheWrite/1M  Tier
------------  --------  ---------  ------------  -------------  ---------------------------------------------
aurora-small  0.200000  0.800000   0.050000      0.250000       -
aurora-large  3.000000  12.000000  0.300000      3.750000       from 8000 prompt tokens: 6.000000 / 18.000000
Embedding model aurora-embed: 0.020000 per 1M tokens.
A model that is not in the table has price: unknown (recorded as unpriced, never as zero).

== Step 2: Run the scripted workload
30 chat sessions (3 users, 2 agents, 10 days) and 14 further ledger rows:
ChatCompletion 1, QueryExpansion 5, RagIngest 2, Reranking 6
The runtime stamps usage with the system clock, so the nine earlier days are written to the stores with their own timestamps; today's supporting calls go through IModelCallUsageRecorder.

== Step 3: The usage report
Day  Sessions  Tokens  Cost
---  --------  ------  --------
D-9  3         22760   0.136676
D-8  3         10230   0.018118
D-7  3         8460    0.029016
D-6  3         21330   0.015628
D-5  3         7560    0.025296
D-4  3         15630   0.066508
D-3  3         8810    0.029636
D-2  3         25530   0.011508
D-1  3         5760    0.017856
D-0  3         6630    0.010118
Agent        Sessions  Tokens  Cost
-----------  --------  ------  --------
support-bot  15        72900   0.014340
analyst      15        59800   0.346020
User    Sessions  Tokens  Cost
------  --------  ------  --------
u-ana   10        34750   0.113030
u-ben   10        61650   0.116380
u-caio  10        36300   0.130950
Model         Tokens  Cost
------------  ------  --------
aurora-embed  30000   0.000600
aurora-large  59800   0.346020
aurora-small  42900   0.013740
Purpose         Tokens  Cost      Unavailable calls
--------------  ------  --------  -----------------
QueryExpansion  1900    0.000620  0
RagIngest       30000   0.000600  0
Reranking       4700    0.001060  1
Executor  Provider   Model         Records  Tokens  Cost      Unpriced
--------  ---------  ------------  -------  ------  --------  --------
lari      fictional  aurora-large  16       59800   0.346020  0
lari      fictional  aurora-small  15       36300   0.012060  0
Sessions 30, tokens 132700, cost 0.360360 USD.
From the table: chat completions cost 0.350280 (93950 tokens), supporting calls and embeddings 0.010080 (38750 tokens).
Report total 0.360360, expected 0.360360; equal to the cent: True; tokens equal: True.
Unavailable-usage calls are kept as rows with unknown cost: 1 row(s), cost unknown.
Partial-usage rows (a failed run, last reported counts): 1, tokens 2150 (a lower bound).
Chat completions of a session in the ledger: 30; the ledger rows are the usage, the sessions only the session count.

== Step 4: Budgets
Tenant currency budget (lifetime): usage is 88% of the limit, alert True, exceeded False.
After one more expensive call: exceeded True; a new run is refused: True.
The run that crossed the limit: BudgetAlert, BudgetExceeded (the alert comes first).
The next run: BudgetAlert, BudgetExceeded; model calls made by it: 0.

== Step 5: What if a price changes?
aurora-large output price 12.000000 -> 10.000000 per 1M (the tier moves with it).
Sessions: cost 0.350280 -> 0.323720 (delta -0.026560), tokens 93950 -> 93950.
Each ledger row keeps the cost it was written with, so a new table prices later calls only; this what-if is a calculation, not a rewrite of old rows.
```

The prices in `data/pricing.json` belong to fictional models and imply no real vendor price. Dates are printed as days before today (`D-9` to `D-0`), so the output does not change from one day to the next.

## Real mode

Opt in with `LARI_SAMPLE_MODE=real` and `LARI_SAMPLE_CONFIRM_COST=1`, and set `OPENROUTER_API_KEY`, `OPENROUTER_MODEL` and `LARI_SAMPLE_PRICING_FILE` (a price table in the format of `data/pricing.json`: your own prices, no default). Enter the key with the secure prompt of [live provider tests](../../docs/operations/live-provider-tests.md) (`Read-Host -AsSecureString`, copied into the variable for that terminal only), never on a command line or in a file. Real mode sends three short prompts to the provider, so it costs a few cents at most and the prompts leave your machine; it then prints the report of the last hour priced with your table. It has not been run. The `provider` of the table must match the provider name the runtime prices the model under, or the cost stays unknown.

## How to extend

Replace `data/pricing.json` with your own table, add rows to `Workload`, or point the report at a durable usage store.
