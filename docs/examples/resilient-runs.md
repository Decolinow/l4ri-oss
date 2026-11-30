← [Examples](index.md) · [Documentation home](../README.md)

# Distributed and resilient runs

A console sample, `Lari/Lari.Samples.ResilientRuns`, that runs two in-process "nodes" over shared stores and shows what the distributed run orchestrator does with agent runs: the exclusive lease, cancellation recorded on another node, an approval pause that is approved and resumed on another node, recovery of an abandoned run, a stopped node that comes back and is fenced out, and runs under injected failures ([execution loop](../runtime/execution-loop.md)). The [distributed sample](distributed.md) routes retrieval and memory work through a control plane and does not execute runs; this sample adds the run execution side. It is for an adopter planning more than one API replica.

## What it shows

- **Lease.** Two nodes are told to process the same run; only the node that holds the lease processes it, and the other writes no state and no event.
- **Cancellation across nodes.** A cancel recorded through the shared cancellation store by one node ends the run on the node that processes it, with one `RunCancelled`.
- **Approval resume on another node.** A run pauses `WaitingForApproval` on one node; another node approves it and resumes it from the saved checkpoint (the transcript is in the checkpoint because the run has no chat session), and the tool runs once.
- **Abandoned run recovery.** A node that stops renewing its lease; after the lease expires `AbandonedRunRecoveryService` fails the run, and a new request is needed (the run is not resumed at an arbitrary step).
- **Lease fencing.** The stopped node then comes back and its model call goes on. The recovery sweep took the lease with a higher fencing token, so the shared bus refuses the old worker's publish: it publishes nothing, stops by itself with `RunLeaseLostException`, leaves the run `Failed` with its single terminal event and the checkpoint unchanged, and the sequences of the run strictly increase. See [Run fencing](../runtime/execution-loop.md#run-fencing).
- **Fault injection.** A failing store call, a failing bus publish and a failing model stream, each checked against the three invariants of the [fault-injection matrix](../runtime/execution-loop.md#fault-injection-matrix).

## Architecture

```mermaid
flowchart TD
    A["node-a (orchestrator + runtime)"] --> SH["Shared stores: runs, checkpoints, events, cancellation, step idempotency"]
    B["node-b (orchestrator + runtime)"] --> SH
    A --> LK["Distributed lock (in-memory offline, Redis real)"]
    B --> LK
    SH --> REC["AbandonedRunRecoveryService"]
    CAN["Cancel request from node-b"] --> SH
    SH --> A
```

Each node is a complete container built with `AddLariSampleHost`, with the shared stores registered first so the host keeps them. Each node wraps them in decorators that count its writes, record the events it published and can fail a call on demand. The model is a `ScriptedChatClient` behind a small gate (`GATE=name` in an agent's system prompt) that keeps a run in flight on one node while another node acts on it. Both nodes use `AddLariDistributedRunOrchestration()`; the sample registers its own `DistributedAgentRunOrchestrator` factory before that call, because the renewal and cancellation poll intervals are constructor arguments and not options.

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Runtime` | `DistributedAgentRunOrchestrator`, `AbandonedRunRecoveryService`, the in-memory run stores, the agent runtime. |
| `Lari.AI.Core` | The ports (`IRunStore`, `IRunEventBus`, `IRunCheckpointStore`, `IRunCancellationStore`, `IRunStepIdempotencyStore`, `IDistributedLockService`). |
| `Lari.Samples.Common` (not a package) | `InMemoryDistributedLockService`, `ManualTimeProvider`, `ScriptedChatClient`, `AddLariSampleHost`, `SampleConsole`. |
| `Lari.AI.Distribution.Redis`, `Lari.AI.Persistence.MongoDB` | Real mode only. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs no key, no network and no container.

## Run it

Windows PowerShell and Linux/macOS (bash) (from the repository root):

```text
dotnet run --project Lari/Lari.Samples.ResilientRuns
```

Add `--json` to print the collected results as one JSON object.

## Expected output

The stable lines of an offline run (the [project README](../../Lari/Lari.Samples.ResilientRuns/README.md#expected-offline-output) has the longer block; `ResilientRunsTests` asserts them):

```text
node-b tried the same run: events 0, run store writes 0, checkpoint writes 0, events published 0, lease refused 1.
node-a finished the run: Completed, events 4, terminal events on the run 1.
Run state: Cancelled. RunCancelled events: 1 (published by node-a).
node-b resumed the run from the saved checkpoint: Completed, events 8.
Tool executions: 1. Answer: The report was issued.
Sweep on node-b after the lease expired: run is Failed, RunFailed events published 1.
The sweep took the lease with fencing token 2, higher than node-a's 1.
A new request on node-b: Completed.
node-a comes back and its model call goes on: the shared bus refused 1 publish(es) carrying its old fencing token, node-a stopped by itself (RunLeaseLostException).
Events node-a published for the run afterwards: 0. The run is still Failed; its checkpoint is unchanged.
Terminal events on the abandoned run: 1. Sequences strictly increase: True. Invariants hold: True.
event bus fails on a tool event: state Failed, terminal event RunFailed x1, sequences increase True, invariants hold True.
```

## What the offline run proves, and what it does not

It proves the behaviors above for two nodes that share the stores by object reference: the lease excludes the second node, the cancellation flag crosses nodes, a decision taken on one node resumes a run on another from the persisted checkpoint, the sweep fails a run only after the lease is free, a worker that lost its lease is refused by the in-memory stores and stops, and the three invariants hold under the injected faults and across the takeover. Each node has its own ownership registry, as each process has one; the registry is local to a process, so two nodes in one process would otherwise see each other's ownerships.

It does **not** prove behavior across processes. Sharing in-memory objects between two in-process nodes simulates shared durable stores: there is no network partition, no clock skew, no serialization boundary and no store that can lose a write. "node-a stops abruptly" is simulated by making its lease renewals hang (the node's process keeps its memory, which is why it can come back below): a real crash has no process left to come back. The scaled intervals are constructor arguments (renewal 40 ms, cancellation poll 20 ms) and the lock and the sweep read a manual clock; the lease duration itself (5 minutes) is a constant of the orchestrator and is expired by advancing that clock.

## Findings about the current behavior

Running the example against the library showed behaviors that matter to anyone planning replicas. They are properties of the library, not of the sample, and the example prints them:

- **A worker that lost its lease is fenced.** When the stopped node comes back (its model call goes on) after recovery ended the run, the run stays `Failed` with exactly one terminal event, and the node can no longer write for it. Lease fencing ties every write to the lease it was made under: each lease acquisition draws a growing fencing token, the recovery sweep's token (2) is higher than the stopped node's (1), the stores refuse the older token, and the refusal makes the node stop. Without it the node would publish an output delta that reuses sequence 2 (the one `RunFailed` took) and a usage event after the terminal event. The example prints the refused publish, the stop, the unchanged checkpoint and `Invariants hold: True`. The guarantee and its limits (what is not fenced, the instant before the new holder's first claim, the Redis key lifetimes) are in [Run fencing](../runtime/execution-loop.md#run-fencing). In real mode the lease and the events are Redis and the runs and checkpoints MongoDB, all fencing-capable; that path was not run.
- **A duplicate dispatch of a finished run keeps its checkpoint.** A second dispatch of a run that already completed takes the lease, records a heartbeat and finds nothing to do (no events, the tool does not run again). The checkpoint the dispatch writes keeps the stored last sequence and last event, so the sample prints the same value before and after. The same rule keeps the last sequence when a dispatch resumes a run after an approval.

Two smaller notes: run heartbeats are stamped with the system clock while the lock and the sweep read an injected `TimeProvider`, so a manual clock for them has to start at the current time (the sample does); and the renewal and cancellation poll intervals can only be set by constructing the orchestrator yourself. When you do, pass the event bus (`eventBus:`) so the orchestrator can fence it; the DI registration resolves it. A decorator around a store, as the sample's node decorators are, must forward the fenced members (`TryPublishAsync`, `TryFenceAsync`, `TryRecordHeartbeatAsync`, `TryCompleteAsync`, `TryUpsertAsync`) or it hides the fencing of the store it wraps.

## Real mode

Real mode is opt-in and was not run while this sample was written. It runs the same scenarios with Redis for the lease, the events, the cancellation flag and the step idempotency, and MongoDB for the runs and the checkpoints, in a database the run creates and drops. The abandoned-run scenario is not run in real mode: the lease is five minutes of real time and the sweep reads the system clock. To try it by hand, freeze a worker (kill its process in a multi-process setup), wait for the lease and the stale threshold, and call the sweep.

| Variable | Meaning |
| --- | --- |
| `LARI_SAMPLE_MODE=real` | Switches to real mode. |
| `LARI_SAMPLE_REDIS` | Required, no default: the Redis connection string. |
| `LARI_SAMPLE_MONGO` | Required, no default: the MongoDB connection string. |
| `LARI_SAMPLE_CONFIRM_COST=1` | Required before the run writes to that infrastructure (no cost is incurred). |

Nothing here has a built-in endpoint; the repository's infrastructure chart or disposable containers provide both services. Do not point it at a production store. Both nodes are still in one process, so real mode shows the stores working, not a multi-process deployment (a process supervisor and Kubernetes are out of scope).

## Extension points

- Add an agent and a scenario in `Cluster.cs` and `ResilientRunsApp.cs`.
- Add a fault row with `node.Probe.FailOnCall(nameof(IRunStore.CompleteAsync), n)` or `FailOnPublish(type)`.
- Replace `SharedLayer.InMemory()` with your own durable implementations of the ports.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| `Real mode needs LARI_SAMPLE_REDIS, LARI_SAMPLE_MONGO` | Real mode has no defaults; set both connection strings and confirm. |
| A sweep never recovers a run | Check that the clock of the lock and of the sweep is the same injected clock and that it started near the current time. |
| `Invariants hold: False` in the abandoned-run step, or the stopped node published events | The lease fencing did not reach a store: a decorator that does not forward the fenced members, a lock service that issues no tokens (`FencingToken` 0), or a store that does not implement fencing. |

## Related documentation

- [Execution loop](../runtime/execution-loop.md) (distributed orchestration, recovery, fault-injection matrix)
- [Distributed sample](distributed.md) (control plane, retrieval and memory workers)
- [Sample template](sample-template.md)
