← [Examples](index.md) · [Documentation home](../README.md)

# Observability showcase

A small ASP.NET Core host, `Lari/Lari.Samples.ObservabilityShowcase`, that runs a scripted Lari.AI workload and prints what the observability packages produce for it: the spans of each run, the metrics the runtime emits and the log lines after redaction. It is for an adopter who wants to see what `ConfigureLariObservability` gives them, and what it does not, before assembling a collector, Loki, Tempo and Grafana. Offline it needs nothing. Real mode sends the same signals to an OTLP endpoint you run.

## What it shows

- One call, `ConfigureLariObservability`, wiring redacted console logging, request correlation and OpenTelemetry traces and metrics ([observability guide](../observability/index.md#configure-a-host)).
- The runtime's own signals: `AgentRun` and `ToolCall` spans, `lari.agent.*` and `lari.tool.invocations` metrics ([runtime instruments](../observability/index.md#runtime-instruments)).
- A `chat <model>` span per model call and the `lari.model.*` metrics, emitted by the runtime for every provider.
- Default log redaction of e-mail, CPF, CNPJ, phone, `Authorization` headers, `sk-` keys, JWT-shaped tokens, `key=value` secrets and deny-listed property names ([redaction](../observability/index.md#redaction)).
- The redaction failure path: the event is dropped and `lari.logs.redaction.failures` counts it.
- The opt-in Prometheus scrape endpoint on its own port, and the start-up guard against relaxed redaction.

## Architecture

```mermaid
flowchart LR
    W["Scripted workload (ScriptedChatClient)"] --> RT["Lari.AI.Runtime"]
    RT --> OT["ConfigureLariObservability (Hosting)"]
    LOG["Injected secrets and personal data"] --> RED["Redaction stage (Logging)"]
    OT --> MEM["In-memory exporters (span, metric, log recorders)"]
    RED --> MEM
    OT -. "--scrape" .-> PROM["Prometheus scrape, own port"]
    OT -. "real mode, OTLP" .-> LGTM["Your collector: Loki, Tempo, Prometheus, Grafana"]
```

In offline mode the sample adds three in-memory exporters to the same tracer provider, meter provider and log pipeline that the host registered, so what it prints is what an OTLP exporter would be given. The model is a `ScriptedChatClient` whose rules are keyed on a marker in each agent's system prompt. The runtime itself records the model-call span and metrics, so the client is not wrapped with `UseOpenTelemetry`.

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Observability.Hosting` | `ConfigureLariObservability`, the scrape-endpoint marker. |
| `Lari.AI.Observability.Logging` | Redaction (`RedactionOptions`, the `lari.logs.redaction.failures` meter). |
| `Lari.AI.Observability.OpenTelemetry` | Tracer and meter provider, resource, sampling. |
| `Lari.AI.Runtime`, `Lari.AI.Core` | The agent runtime, `LariDiagnostics`, retrieval and tool registry. |
| `OpenTelemetry.Exporter.Prometheus.AspNetCore` | The opt-in scrape endpoint; the same pinned pre-release build as the reference API. No packed package depends on it. |
| `Lari.Samples.Common` (not a package) | `ScriptedChatClient`, `AddLariSampleHost`, `SampleConsole`, `SampleMode`. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs no key, no network and no container. Real mode needs an OTLP endpoint you run.

## Run it

Windows PowerShell and Linux/macOS (bash) (the same command, from the repository root):

```text
dotnet run --project Lari/Lari.Samples.ObservabilityShowcase
dotnet run --project Lari/Lari.Samples.ObservabilityShowcase -- --scrape
```

Options: `--scrape` maps the Prometheus endpoint on a free loopback port and queries it; `--json` prints the results as one JSON object; `--hold` keeps the host open until Ctrl+C. The process console is diverted to memory during an offline run (the host always writes a console sink), so the printed report stays stable.

## Expected output

The stable lines of an offline run (the [project README](../../Lari/Lari.Samples.ObservabilityShowcase/README.md#expected-offline-output) has the full block; `ShowcaseTests` asserts them):

```text
LARI sample: Observability showcase
Mode: offline
== Step 2: Run the scripted workload
Run support-desk: completed
Run triage-desk: completed
Run flaky-upstream: failed
== Step 3: Span trees (one trace per run)
AgentRun lari.agent.name=support-desk gen_ai.operation.name=invoke_agent
  chat scripted-model ...
  ToolCall lari.tool.name=lookup_runbook gen_ai.operation.name=execute_tool
  chat scripted-model ...
AgentRun lari.agent.name=triage-desk gen_ai.operation.name=invoke_agent
  chat scripted-model ...
  AgentDelegation
    AgentRun lari.agent.name=runbook-specialist gen_ai.operation.name=invoke_agent
  ...
== Step 6: Redaction failure
lari.logs.redaction.failures = 1
The event reached a sink: no (it was dropped, never forwarded unredacted).
```

With `--scrape` a step lists the status of `/metrics` on the scrape port (200), on the other port (404) and of an unknown path (404), and the `lari_*` families in the body.

## What the offline run proves, and what it does not

It proves that, for this workload, the packages export the spans and metrics above, that every injected value is masked in the console sink, in the redacted sink and in the scrape body, that a failing redaction drops the event and is counted, and that the scrape endpoint follows its two opt-ins and its port rule.

It does not prove anything about a real collector, Loki, Tempo or Grafana: the compose file and the dashboard were written from the documented signal names and were **not** started while the sample was written (no image was pulled). The image reference is a required variable, and the provisioning paths and datasource ids in the compose file and the dashboard are assumptions to check once, by a person, against the image you choose. Redaction is pattern-based and covers logs only: run events and tool arguments are not redacted (see [streaming security notes](../streaming/index.md)), which is why the sample never prints a run event message.

## Where these signals appear in the reference stack

The platform ships an opt-in observability stack (Compose overlay and Helm templates) with eight generated Grafana dashboards, so the signals this sample prints are the ones those dashboards read. The sample does not start that stack, and it ships its own single-container compose file and dashboard (`observability/`); this table only maps what the offline run prints to where the same signal is shown in the reference stack, as the [dashboards](../observability/index.md#dashboards) section describes them. A panel whose metric does not exist is not generated, so the dashboards show only what the platform emits.

| Signal in this sample | Reference dashboard | What to look at |
| --- | --- | --- |
| `AgentRun` and `ToolCall` spans, `lari.agent.*`, `lari.tool.invocations` | Agents and runs (`lari-agents`) | Runs by outcome, duration percentiles, tool calls by tool and outcome. |
| `chat <model>` spans and `lari.model.calls`, `lari.model.tokens`, `lari.model.cost` | Models and cost (`lari-models`) | Tokens, cost, latency by provider. The **cache hit ratio** panel divides the `cache_read` tokens of `lari.model.tokens` by its `input`, `cache_read` and `cache_write` tokens (see [Model calls](../observability/index.md#model-calls) for what each provider reports). The scripted model of this sample reports no cache tokens, so the sample cannot show it. |
| Redacted logs and `lari.logs.redaction.failures` | Logs and traces (`lari-logs`) | Error and warning templates, every log line of one run, and the trace of one run through Tempo. |
| The trace of one run (one span tree per run) | The run trace in the web console and the Tempo searches of `lari-logs` | The ordered events of the run next to its spans; see the [run trace screen](../frontend/index.md). |

The usage ledger, not a metric, answers billing questions per tenant, user and agent; the [cost governance example](cost-governance.md) shows that side.

## Findings about the current signals

Running the sample against the library showed behaviours that an adopter should know. They are properties of the library as it is, not of the sample:

- **The runtime nests its spans.** The runtime sets the run's `AgentRun` span as the current activity around every step of its loop, so the tool calls, the delegations and the model calls of a run are children of the run, and the `AgentRun` of a delegated specialist is under the `AgentDelegation` span of its parent. In a web host the request span is the root; in this sample, which opens no span of its own, the `AgentRun` is. See [runtime spans](../observability/index.md#runtime-spans).
- **No `UseOpenTelemetry` wrapper.** The model-call span of this sample comes from the runtime (see [Model calls](../observability/index.md#model-calls)). A host that also wraps its chat client with `UseOpenTelemetry` counts each call twice, and the wrapper span becomes a child of the runtime span.
- **`lari.agent.run_outcomes` counts a run once.** The runtime records the outcome once, when it ends the run.
- **The budget metric is not exercised.** The runtime counts budget alerts and stops in `lari.budget.outcomes` (tag `outcome`: `alert` or `exceeded`), but this workload sets no budget, so the metric does not appear in the run. The dashboard shows token usage from `gen_ai.client.token.usage`.

## Real mode

Real mode is opt-in: `LARI_SAMPLE_MODE=real` and `LARI_SAMPLE_OTLP_ENDPOINT` (no default; without it the sample prints a refusal and exits 2). `LARI_SAMPLE_OTLP_PROTOCOL` is `grpc` (default) or `http/protobuf`. Logs and traces go through the OTLP log and trace paths of `ConfigureLariObservability`, and metrics are pushed over OTLP (one metric path only: `--scrape` is refused in real mode).

There is no cost and no key: the workload is still scripted. What leaves the machine is the telemetry of this process: spans, metrics and the redacted logs, which carry only synthetic patterns. Start a collector yourself, for example with `Lari/Lari.Samples.ObservabilityShowcase/observability/compose.yaml`, which refuses to start until `LARI_LGTM_IMAGE` and `GRAFANA_ADMIN_PASSWORD` are set (enter the password with the secure prompt in [live provider tests](../operations/live-provider-tests.md), never on a command line or in a file) and publishes its ports on the loopback interface only. Do not run it on a machine where you cannot spare the image download (a gigabyte is typical).

Sampling is 100 percent by default (`Lari:Observability:Traces:SamplingRatio`). `tenant_id` is a structured field on log records and not a default label; do not allow-list it as a Loki label unless you accept the cardinality. The scrape endpoint is anonymous: keep it off any public ingress.

## Extension points

- Add the name of your own `ActivitySource` or `Meter` to the arguments of `ConfigureLariObservability` in `ShowcaseApp.cs`.
- Add a redaction case in `ShowcaseWorkload.LogSensitiveValues` and assert it in `ShowcaseTests`.
- Replace the in-memory exporters with real ones by configuring `Lari:Observability:Otlp:*`.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| `Refusing to send OTLP: set LARI_SAMPLE_OTLP_ENDPOINT` | Real mode needs the endpoint of your collector; there is no default. |
| `Start-up refused: Logging:Redaction:Justification is required` | A relaxed redaction setting needs a written justification of at least 10 characters. |
| `--scrape` answers 404 on the main port | By design: only the scrape port serves `/metrics`. |
| The spans of a run are separate traces | The `AgentRun` span is the root only when nothing else is current. A host that wants a request span above it must keep that span current while it reads the run stream. |
| Compose says a variable is required | Set `LARI_LGTM_IMAGE` and `GRAFANA_ADMIN_PASSWORD`; there are no defaults. |

## Related documentation

- [Observability](../observability/index.md) (signal paths, keys, redaction, runtime instruments)
- [Sample template](sample-template.md)
- [Live provider tests](../operations/live-provider-tests.md) (the secure prompt pattern)
