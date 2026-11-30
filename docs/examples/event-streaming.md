← [Examples](index.md) · [Documentation home](../README.md)

# Run event streaming and consumption

This example shows how a run becomes a stream that a UI or a pipeline can consume. A scripted agent runs on an ASP.NET Core host; the event router sends each event to three sinks; one consumer follows the run live and replays it over the SignalR run hub, and another reads a Kafka-shaped file and puts the events back in order. It is for adopters who build chat UIs, dashboards or event pipelines on `AgentRunEvent`. It runs offline, with the real `KafkaEventSink` publishing through a fake producer.

## What it shows

- The event path from [`IRunEventBus`](../streaming/index.md#event-delivery-and-multi-instance-behavior) through `LariEventStreamingObserver` and `DefaultEventRouter` to sinks, with [routes, event-type lists and metadata filters](../streaming/index.md#configuration-reference).
- A custom `ILariEventSink` (`console`), the durable history sink (`durable-history`) and the real Kafka sink with its [public producer seam](../streaming/index.md#supplying-your-own-producer).
- The run hub (`/hubs/lari/runs`): replay from the durable history, the live tail, reconnect with `afterSequence`, and approving a tool through the hub ([host API](../web/host-api.md)).
- The Kafka record shape: key, JSON value and the `lari-event-id` and `lari-schema-version` headers, with the consumer rules the guide states (de-duplicate by event id, order by `Sequence`).
- Tenant isolation at two places: the route filter (`TenantId`) and the hub's run access check.

## Architecture

```mermaid
flowchart LR
    RUN["Scripted agent run"] --> BUS["IRunEventBus"]
    BUS --> OBS["LariEventStreamingObserver"]
    OBS --> RT["DefaultEventRouter (routes, filters)"]
    RT --> HIST["durable-history sink"]
    RT --> CON["console sink (custom ILariEventSink)"]
    RT --> KAFKA["KafkaEventSink (the real class)"]
    KAFKA --> FAKE["FileKafkaProducer (fake IProducer)"]
    BUS --> HUB["AgentRunHub /hubs/lari/runs"]
    HIST --> HUB
    HUB --> C1["HubClient: replay and live tail"]
    FAKE --> FILE["kafka-records.jsonl"]
    FILE --> C2["JsonlConsumer: de-duplicate, reorder"]
```

The scripted model (`Lari.Samples.Common`) plays one run for the tenant A agent `ops-agent`: it delegates to `specialist`, calls `lookup_order` (read only), asks for `refund_order` (Destructive, so it needs approval) and, after the approval, answers. Tenant B has a second agent that only answers, so the filters have two tenants to separate.

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Core`, `Lari.AI.Runtime` | Agents, the in-memory runtime, run events and stores. |
| `Lari.AI.Extensions.Web` | Controllers (`/api/auth`, `/api/lari/runs`), bearer authentication and the run hub. |
| `Lari.AI.Data.Streaming` | Router, observer, route options and the durable history sink. |
| `Lari.AI.Data.Streaming.Kafka` | `KafkaEventSink` and `AddLariKafkaEventSink`. |
| `Lari.Samples.Common` (not a package) | Scripted chat client and `AddLariSampleHost`. |
| `Lari.Samples.EventStreaming.Consumer` (sample project) | `HubClient`, `JsonlConsumer`, `RunEventView`; no package dependencies. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else: no key, no network beyond loopback, no broker.

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.EventStreaming
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.EventStreaming
```

Option `--json` prints one JSON object (the event sequences and the record count) instead of the text. The host listens on `127.0.0.1` and a free port only. The records file goes under the system temp folder.

## Expected output

An offline run prints these lines every time (the smoke test asserts them):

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
    4  DelegationStarted
    5  RunStarted
    6  OutputDeltaProduced
    7  UsageRecorded
    8  DelegationCompleted
    9  ModelRequestStarted
   10  UsageRecorded
   11  ToolCallRequested
   12  ToolCallStarted
   13  ToolCallCompleted
   14  ModelRequestStarted
   15  UsageRecorded
   16  ToolCallRequested
   17  ApprovalRequested
   18  ApprovalDecided
   19  AgentStarted
   20  ToolCallRequested
   21  ToolCallStarted
   22  ToolCallCompleted
   23  ModelRequestStarted
   24  OutputDeltaProduced
   25  UsageRecorded
   26  RunCompleted
The same decision sent a second time was refused by the hub.

== Step 4: Run 2 (tenant-b): a second tenant, for the filter
Run 2 completed.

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
    2  UsageRecorded
    3  ToolCallRequested
    4  DelegationStarted
    7  UsageRecorded
    8  DelegationCompleted
   10  UsageRecorded
   11  ToolCallRequested
   13  ToolCallCompleted
   15  UsageRecorded
   16  ToolCallRequested
   17  ApprovalRequested
   20  ToolCallRequested
   22  ToolCallCompleted
   25  UsageRecorded
   26  RunCompleted
Sequences the route did not forward (filtered by design): 10
A scrambled copy (reversed, two records written twice): 2 duplicates dropped, order restored by Sequence.
```

How to read it:

- Event 5 (`RunStarted`) and event 6 (`OutputDeltaProduced`) belong to the delegated child run; the runtime copies a child's events onto the root run's stream, in one sequence, with `SourceRunId` set.
- The Kafka route forwards only seven event types and only `tenant-a`, so sequences such as 1, 5 and 6 are missing from the file by design. The `ToolCallRequested` records went to the topic `lari-tool-calls` and the others to `lari-events`; because the topic map splits one run across two topics, only the `Sequence` puts them back in order.
- The 29 and 4 on the console line count the child run's own events too.

## What each event type tells a UI

See the table in the [sample README](../../Lari/Lari.Samples.EventStreaming/README.md#what-each-event-type-tells-a-ui). The short version: stream `OutputDeltaProduced` into the message, show `ToolCallRequested` to `ToolCallCompleted` as a tool row, stop on `ApprovalRequested` until a person decides, add up `UsageRecorded`, and stop on `RunCompleted`, `RunFailed` or `RunCancelled`.

## Real mode

Real mode sends run events to a Kafka broker you name. Events can contain user and tool content, so the topic is sensitive data ([security notes](../streaming/index.md#security-notes)). The sample still uses the scripted model, so there is no model cost.

```powershell
$env:LARI_SAMPLE_MODE = "real"
$env:LARI_SAMPLE_KAFKA_BOOTSTRAP = "<host:port of your broker>"
dotnet run --project Lari/Lari.Samples.EventStreaming
```

- The broker address has no default; real mode is refused without it, and offline mode ignores it.
- Create the topics `lari-events` and `lari-tool-calls` first; the package does not create topics.
- SASL and TLS are not read by this sample. Configure `KafkaStreamingOptions` in your own host from a secret store; never put a password in a file or on a command line.
- The output repeats the single forwarder rule: run the observer on exactly one instance and set `Lari:Streaming:ObserverEnabled=false` on the others.
- This path was not run against a broker in this repository.

## Extension points

- A new destination: implement `ILariEventSink`, register it and add a route with `IncludedEventTypes` and `MetadataFilters`.
- Your own producer: `AddLariKafkaEventSink(sp => producer, configure, ownsProducer)`.
- A UI: connect with `HubConnection` from `Microsoft.AspNetCore.SignalR.Client` or `@microsoft/signalr`, call `SubscribeRun(runId, afterSequence)` and handle `OnEvent`; a tool decision arrives as the run event `ApprovalDecided`. Connect with WebSockets only (`skipNegotiation: true`), so the connection needs no sticky session behind several replicas.

## Findings and limits

- The sample has its own small SignalR client (`HubClient`) because `Microsoft.AspNetCore.SignalR.Client` is not in the central package list. It implements only what this hub needs and has no reconnect. A production consumer uses the official client.
- SignalR runs one hub call per connection at a time by default, and `SubscribeRun` does not return until the run ends, so the approval is sent on a second connection.
- The Kafka key is the bare run id (the guid text), as the [streaming guide](../streaming/index.md#event-delivery-and-multi-instance-behavior) describes.
- A refused hub call shows only a generic error to the client unless `HubOptions.EnableDetailedErrors` is on. The sample enables it on its loopback host to show the reason.
- Out of scope: a web UI, exactly-once delivery (the guide says there is none), leader election, a schema registry and creating topics.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| Real mode prints "Real mode needs LARI_SAMPLE_KAFKA_BOOTSTRAP" | Set the variable for the terminal, with the address of a broker you run. |
| A consumer sees events twice after a restart | Delivery is at least once; de-duplicate by `lari-event-id`. |
| Events of one run arrive out of order across topics | Order by `Sequence`; a topic map splits the run. |
| The hub says the run is not found | The token's tenant or user is not the run's; the hub admits the run's owner or an administrator of its tenant. |

## Related documentation

- [Event streaming](../streaming/index.md), [host API](../web/host-api.md) and [execution loop](../runtime/execution-loop.md#approval-flow).
- [Sample template](sample-template.md) and [example index](index.md).
