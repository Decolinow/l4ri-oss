# Lari.Samples.EventStreaming

Run event streaming and consumption, offline. One process starts an ASP.NET Core host on a loopback port, runs a scripted agent (tool call, delegation, an approval request, usage), routes every run event to three sinks and then consumes the events two ways: live and replayed over the SignalR run hub, and from a Kafka-shaped file with de-duplication and re-ordering. The full guide is [docs/examples/event-streaming.md](../../docs/examples/event-streaming.md).

Offline by default: no key, no network, no broker, no container. The real `KafkaEventSink` runs against a fake producer through its public producer seam, so topic mapping, record key, value and headers are the real ones.

## Architecture

```mermaid
flowchart LR
    RUN["Scripted agent run"] --> BUS["IRunEventBus"]
    BUS --> OBS["LariEventStreamingObserver"]
    OBS --> RT["DefaultEventRouter (routes, filters)"]
    RT --> HIST["durable-history sink"]
    RT --> CON["console sink (custom ILariEventSink)"]
    RT --> KAFKA["KafkaEventSink (real class)"]
    KAFKA --> FAKE["FileKafkaProducer (fake IProducer)"]
    BUS --> HUB["AgentRunHub /hubs/lari/runs"]
    HIST --> HUB
    HUB --> C1["HubClient: replay + live tail"]
    FAKE --> FILE["kafka-records.jsonl"]
    FILE --> C2["JsonlConsumer: dedupe, reorder"]
```

## Packages used

`Lari.AI.Core`, `Lari.AI.Runtime`, `Lari.AI.Extensions.Web` (controllers, bearer authentication, the run hub), `Lari.AI.Data.Streaming` (router, observer, durable history sink), `Lari.AI.Data.Streaming.Kafka` (the Kafka sink), plus `Lari.Samples.Common` (scripted model, host composition) and `Lari.Samples.EventStreaming.Consumer` (this sample's consumers, no package dependencies).

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else.

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.EventStreaming
dotnet run --project Lari/Lari.Samples.EventStreaming -- --json
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.EventStreaming
```

The host listens only on `127.0.0.1` and a free port, and stops when the run ends. The Kafka-shaped file is written under the system temp folder (`lari-samples/event-streaming/<id>/kafka-records.jsonl`).

## Expected output (offline)

The same lines on every run (ids, ports and timestamps are not printed):

```text
LARI sample: Run event streaming and consumption
Mode: offline

== Step 1: Start the host and show the routes
Host: loopback only, run hub at /hubs/lari/runs
route  console          all event types; no filter
route  durable-history  all event types; no filter
route  kafka            7 event types; TenantId=tenant-a

== Step 2: Sign in one synthetic administrator to two tenants (tokens are never printed)
alice has a session in tenant-a and another in tenant-b

== Step 3: Run 1 (tenant-a): live consumer, tool call, delegation, approval
Approval requested for a Destructive tool; the consumer has seen 17 events and the run is paused.
Approved over a second connection; the run resumed and the live tail ended at the terminal event.
live events (26):
    1  RunStarted
    2  UsageRecorded
    3  ToolCallRequested
    ...
   17  ApprovalRequested
   18  ApprovalDecided
   ...
   26  RunCompleted
The same decision sent a second time was refused by the hub.

== Step 5: Replay after the run (from the durable history)
From the start: 26 events, sequences 1..26.
After sequence 17: 9 events, sequences 18..26.
The replay equals the live tail: same ids, no duplicate, no gap, last sequence 26.
A user of another tenant is refused: the hub says the run is not found or access is denied.

== Step 6: Route decisions
console sink : 30 events of tenant-a, 4 events of tenant-b (catch-all)
kafka sink   : 17 records, tenants in the file: tenant-a; only listed event types, only tenant-a
record headers: lari-event-id and lari-schema-version on every record

== Step 7: Consume the Kafka-shaped file: de-duplicate and reorder
run 1 in the file: 15 events on topics lari-events, lari-tool-calls
...
Sequences the route did not forward (filtered by design): 10
A scrambled copy (reversed, two records written twice): 2 duplicates dropped, order restored by Sequence.
```

(The guide has the full listing.) The smoke test project `Lari.Samples.EventStreaming.Tests` asserts these lines and the properties behind them, in about four seconds.

## What each event type tells a UI

The enum is `AgentRunEventType` in `Lari/Lari.AI.Core/Runs/Domain/AgentRunEvent.cs`. Values are persisted as numbers, so new members are only ever appended.

| Event type | What a UI or pipeline learns from it |
| --- | --- |
| `RunCreated`, `RunStarted`, `AgentStarted` | A run (or a delegated child run) began; show a spinner and the agent name. |
| `ContextAssemblyStarted`, `RetrievalCompleted` | Context is being assembled; retrieval finished. |
| `ModelRequestStarted` | A model call started (one per loop iteration). |
| `OutputDeltaProduced` | A chunk of answer text. Append it to the message being drawn. |
| `ReasoningDeltaProduced` | A chunk of the model's reasoning text, separate from the answer. |
| `ToolCallRequested` | The model asked for one or more tools; show a pending tool row. |
| `ApprovalRequested` | The run is paused until a person decides; `Data` has the call id, tool name and arguments. Call `ApproveTool` or `RejectTool` on the hub. |
| `ApprovalDecided` | A person decided; `Data` has `toolCallId`, `decision` (`approved` or `rejected`), `decidedBy` and, for a rejection, `reason`. It reaches every consumer, whichever replica took the decision; the run continues with `AgentStarted`. |
| `ToolCallStarted`, `ToolCallProgressed`, `ToolCallCompleted` | Tool execution lifecycle and its result. |
| `DelegationStarted`, `DelegationCompleted` | A child agent run began or ended; `Data` names the child. Child events are also copied onto the root run's stream with `SourceRunId` set. |
| `UsageRecorded` | Tokens and cost of one model call. Sum them for a running total. |
| `ArtifactProduced` | A file or other artifact was produced. |
| `GenerationRecorded` | A tool generated media; `Data` has `kind`, `provider`, `modelId`, `estimatedCost` (null when no price is known) and `currency`. |
| `RunCompleted`, `RunFailed`, `RunCancelled` | Terminal events; stop the spinner. |
| `ToolAuthorizationDenied` | A tool call was refused for the caller. |
| `BudgetAlert`, `BudgetExceeded` | A budget threshold was crossed; the run ends on `BudgetExceeded`. |
| `ContextCompacted`, `ContextLimitExceeded` | The context was shortened; or it stayed too large and the run failed. |
| `SkillActivated`, `SkillSearchPerformed` | A skill was searched or read, and its tools granted. |
| `DomainStageCompleted` | A module's own workflow completed a stage. |
| `CitationsRecorded`, `AttachmentsStaged` | External CLI attempt sources and staged files. |

`Sequence` increases strictly inside one run. Use it to order events and, with `afterSequence`, to resume.

## Real mode

Real mode sends run events, which can contain user and tool content, to a Kafka broker you name. There is no cost beyond the broker, and the sample uses the scripted model in both modes, so no model key is involved.

```powershell
$env:LARI_SAMPLE_MODE = "real"
$env:LARI_SAMPLE_KAFKA_BOOTSTRAP = "<host:port of your broker>"
dotnet run --project Lari/Lari.Samples.EventStreaming
```

- `LARI_SAMPLE_KAFKA_BOOTSTRAP` has no default; real mode is refused without it. The sample never builds a broker-backed producer in offline mode (the package default would be `localhost:9092`).
- The package does not create topics. Create `lari-events` and `lari-tool-calls` first.
- Broker credentials (SASL) are not read by this sample. To use them, set `KafkaStreamingOptions` in your own host from a secret store, as [streaming](../../docs/streaming/index.md#configuration-reference) describes; never put a password in a file or a command line.
- Observer rule: with a shared event bus, run the observer on exactly one instance and set `Lari:Streaming:ObserverEnabled=false` on the others, or each instance forwards each event again. The real-mode output repeats this rule.
- Real mode is code and documentation only here: it was not run against a broker.

## Notes on what the sample found

- **No SignalR client package.** `Microsoft.AspNetCore.SignalR.Client` is not in central package management, so `Lari.Samples.EventStreaming.Consumer` has `HubClient`, a small client for the documented SignalR JSON protocol over a WebSocket (handshake, invocation, completion, `OnEvent`). A real consumer should use `HubConnection`, which also negotiates, reconnects and keeps the connection alive.
- **One hub call at a time per connection.** `SubscribeRun` does not return until the run ends, and SignalR runs one hub call per connection at a time by default, so the approval goes over a second connection.
- **Kafka record key.** The key is the bare run id (the guid text), as the streaming guide says.
- **Hub errors.** Without detailed errors a client sees only "An unexpected error occurred invoking ..." for a refused call. The sample turns `HubOptions.EnableDetailedErrors` on for its loopback host so the reason is visible; leave it off on a host that serves other people.
- **Run ids and content.** Events carry user and tool content ([streaming security notes](../../docs/streaming/index.md#security-notes)). The sample passes only synthetic scripted text; a real host should treat the topic and the hub as sensitive.

## How to extend

- Add your own sink: implement `ILariEventSink` (one method), register it and add a `SinkRouteOptions` with a name, `IncludedEventTypes` and `MetadataFilters` (`TenantId`, `AgentName`, `SessionId`, `RunId`, `RootRunId`, `ParentRunId`, `SourceRunId`).
- Replace the fake producer with your own `IProducer<string, string>` through `AddLariKafkaEventSink(sp => producer, configure)`; pass `ownsProducer: true` to give the sink the producer's lifetime.
- Point the stand-alone consumer at a running host: see the [consumer README](../Lari.Samples.EventStreaming.Consumer/README.md).
