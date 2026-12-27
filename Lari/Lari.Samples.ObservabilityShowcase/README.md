# Lari.Samples.ObservabilityShowcase

A small ASP.NET Core host that runs a scripted Lari.AI workload (a support agent with a retrieval tool, a triage agent that delegates, an agent whose model call fails) and shows what the observability packages produce for it: spans, metrics and redacted logs. Offline it needs nothing; real mode sends the same signals to an OTLP collector you run yourself. The full guide is [docs/examples/observability-showcase.md](../../docs/examples/observability-showcase.md).

## Architecture

```mermaid
flowchart LR
    W["Scripted workload (ScriptedChatClient)"] --> RT["Lari.AI.Runtime (AgentRun, ToolCall spans, run metrics)"]
    RT --> OT["ConfigureLariObservability (Hosting)"]
    LOG["Injected secrets and personal data"] --> RED["Redaction stage (Logging)"]
    OT --> MEM["In-memory exporters of the sample"]
    RED --> MEM
    OT -. "--scrape (opt-in)" .-> PROM["/metrics on its own port"]
    OT -. "real mode" .-> OTLP["OTLP collector (your Grafana LGTM)"]
```

## Packages used

`Lari.AI.Observability.Hosting`, `Lari.AI.Observability.Logging`, `Lari.AI.Observability.OpenTelemetry`, `Lari.AI.Runtime`, `Lari.AI.Core`, and the pinned `OpenTelemetry.Exporter.Prometheus.AspNetCore` (the same pre-release build as the reference API) for the opt-in scrape endpoint. The offline doubles come from `Lari.Samples.Common`.

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs no key, no network and no container. Real mode needs a collector with an OTLP endpoint (see below).

## Run

Windows PowerShell, from the repository root:

```powershell
dotnet run --project Lari/Lari.Samples.ObservabilityShowcase
dotnet run --project Lari/Lari.Samples.ObservabilityShowcase -- --scrape
dotnet run --project Lari/Lari.Samples.ObservabilityShowcase -- --json
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.ObservabilityShowcase
dotnet run --project Lari/Lari.Samples.ObservabilityShowcase -- --scrape
```

Options: `--scrape` maps the Prometheus endpoint on a free loopback port and queries it; `--json` prints the collected results as one JSON object; `--hold` keeps the host open after the report until Ctrl+C.

## Expected offline output

The smoke test asserts these lines (ids, durations and timestamps are never printed):

```text
LARI sample: Observability showcase
Mode: offline

== Step 1: Start the host
service.name: lari-observability-showcase
deployment.environment: sample
Log path: console only (no OTLP or Loki endpoint is configured). Traces and metrics: in-memory exporters of this sample.
Scrape endpoint: off (the default).
Trace sampling: 100 percent (Lari:Observability:Traces:SamplingRatio, default 1).

== Step 2: Run the scripted workload
Run support-desk: completed
Run triage-desk: completed
Run flaky-upstream: failed

== Step 3: Span trees (one trace per run)
AgentRun lari.agent.name=support-desk gen_ai.operation.name=invoke_agent
  chat scripted-model lari.agent.name=support-desk gen_ai.operation.name=chat gen_ai.request.model=scripted-model
  ToolCall lari.tool.name=lookup_runbook gen_ai.operation.name=execute_tool
  chat scripted-model lari.agent.name=support-desk gen_ai.operation.name=chat gen_ai.request.model=scripted-model
AgentRun lari.agent.name=triage-desk gen_ai.operation.name=invoke_agent
  chat scripted-model lari.agent.name=triage-desk gen_ai.operation.name=chat gen_ai.request.model=scripted-model
  AgentDelegation
    AgentRun lari.agent.name=runbook-specialist gen_ai.operation.name=invoke_agent
      chat scripted-model lari.agent.name=runbook-specialist gen_ai.operation.name=chat gen_ai.request.model=scripted-model
  chat scripted-model lari.agent.name=triage-desk gen_ai.operation.name=chat gen_ai.request.model=scripted-model
AgentRun lari.agent.name=flaky-upstream gen_ai.operation.name=invoke_agent [error]
  chat scripted-model lari.agent.name=flaky-upstream gen_ai.operation.name=chat gen_ai.request.model=scripted-model [error]

== Step 4: Metrics emitted by the run
lari.access.cache.l1.entries [LongGauge] total=0
lari.agent.delegation_depth [Histogram] total=4
lari.agent.run_duration [Histogram] total=3
lari.agent.run_failures [LongSum] total=1
lari.agent.run_outcomes [LongSum] total=4
lari.agent.runs [LongSum] total=4
lari.background.actions.oldest_pending_age [DoubleGauge] total=0
lari.budget.holds.live [LongGauge] total=0
lari.ledger.outbox_pending [LongGauge] total=0
lari.logs.redaction.failures [LongSum] total=1
lari.memory.graph.queue.depth [LongGauge] total=0
lari.memory.graph.queue.oldest_age [DoubleGauge] total=0
lari.memory.reindex.active [LongGauge] total=0
lari.memory.vector.queue.oldest_age_seconds [DoubleGauge] total=0
lari.memory.vector.queue.pending [LongGauge] total=0
lari.model.call.duration [Histogram] total=6
lari.model.calls [LongSum] total=6
lari.model.time_to_first_token [Histogram] total=5
lari.model.tokens [LongSum] total=737
lari.model.unpriced_calls [LongSum] total=7
lari.rag.query.duration [Histogram] total=1
lari.rag.query.results [Histogram] total=1
lari.run.iterations [Histogram] total=3
lari.run.tool_calls [Histogram] total=3
lari.tool.duration [Histogram] total=1
lari.tool.invocations [LongSum] total=1
Other instrumentation metrics (ASP.NET Core, HttpClient, .NET runtime) are exported too and not listed.
lari.agent.run_outcomes points:
  agent=flaky-upstream,status=failed 1
  agent=runbook-specialist,status=completed 1
  agent=support-desk,status=completed 1
  agent=triage-desk,status=completed 1

== Step 5: Redacted log lines of the sample
[INF] Customer "[redacted:email]" with CPF "[redacted:cpf]" and company CNPJ "[redacted:cnpj]" called from "[redacted:phone]"
[ERR] Connection failed for "Host=db.example.test;User=app;Password=[redacted]"
(...one line per redaction rule)

== Step 6: Redaction failure
lari.logs.redaction.failures = 1
  exception.type=RedactionProbeException 1
The event reached a sink: no (it was dropped, never forwarded unredacted).

== Step 7: Redaction guard
Relaxed redaction without a justification is refused: Logging:Redaction:Justification is required ...
```

The sample opens no span of its own: each run is one trace rooted at its `AgentRun` span, the tool call and the delegation are its children, the specialist's run is under the delegation, and the model-call spans (`chat <model>`, emitted by the runtime) are under the run that made the call. The [observability guide](../../docs/observability/index.md#runtime-spans) lists the span names and tags.

## Real mode

Real mode is opt-in and sends logs, traces and metrics of this process to a collector you run. The workload itself stays scripted: there is no model call, no provider key and no cost. The logs carry only the synthetic personal-data patterns of the sample, masked before export.

| Variable | Meaning |
| --- | --- |
| `LARI_SAMPLE_MODE=real` | Switches to real mode. |
| `LARI_SAMPLE_OTLP_ENDPOINT` | Required, no default. For example the OTLP gRPC address of your collector. Without it the sample refuses to start. |
| `LARI_SAMPLE_OTLP_PROTOCOL` | Optional: `grpc` (default) or `http/protobuf`. |

`observability/compose.yaml` starts one Grafana LGTM container (Loki, Tempo, Prometheus and Grafana behind an OTLP receiver) with a provisioned dashboard `observability/dashboards/lari-showcase.json`. It has no default secret: it refuses to start until `LARI_LGTM_IMAGE` and `GRAFANA_ADMIN_PASSWORD` are set in your terminal (enter the password with the secure prompt of [live provider tests](../../docs/operations/live-provider-tests.md), never on a command line or in a file). Ports are published on the loopback interface only. The offline run never reads or starts it, and it was not started while this sample was written: its image tag, provisioning paths and datasource ids are unverified.

## How to extend

- Add your own `ActivitySource` or `Meter` name to the `additionalActivitySources` and `additionalMeters` arguments of `ConfigureLariObservability` in `ShowcaseApp.cs`.
- Add a redaction case: write one more line in `ShowcaseWorkload.LogSensitiveValues` and assert it in `ShowcaseTests`.
- Point a real Prometheus at the `--scrape` port (keep it off any public ingress: the endpoint is anonymous).

The platform's own observability stack ships eight Grafana dashboards for the same signals (agents and runs, models and cost with a cache hit ratio, logs and traces). The guide has a [table that maps what this sample prints to those dashboards](../../docs/examples/observability-showcase.md#where-these-signals-appear-in-the-reference-stack); it was not run against that stack.
