# Lari.Samples.ResilientRuns

A console sample that runs two "nodes" (`node-a` and `node-b`, two complete in-process hosts) over shared stores and shows what the distributed run orchestrator does with agent runs: the exclusive lease, cancellation recorded on another node, an approval pause that is approved and resumed on another node, recovery of an abandoned run, a stopped node that comes back and is fenced out by its lease's fencing token, and runs under injected store and bus failures. It complements the retrieval and memory samples of the [distributed guide](../../docs/examples/distributed.md), which do not execute runs. The full guide is [docs/examples/resilient-runs.md](../../docs/examples/resilient-runs.md).

Sharing in-memory objects between two in-process nodes **simulates** shared durable stores. It is not proof of behavior across processes.

## Architecture

```mermaid
flowchart TD
    A["node-a (orchestrator + runtime)"] --> SH["Shared stores: runs, checkpoints, events, cancellation, step idempotency"]
    B["node-b (orchestrator + runtime)"] --> SH
    A --> LK["Distributed lock (in-memory offline, Redis real)"]
    B --> LK
    SH --> REC["AbandonedRunRecoveryService (swept directly)"]
    CAN["Cancel request from node-b"] --> SH
    SH --> A
```

Each node wraps the shared stores in decorators that count its writes, record what it published and can fail a call on demand; they forward the fenced members of the ports, as any decorator must. Each node has its own `RunOwnershipRegistry`, as each process has one.

## Packages used

`Lari.AI.Runtime` (`DistributedAgentRunOrchestrator`, `AbandonedRunRecoveryService`, the in-memory stores, the runtime), `Lari.AI.Core` (ports), `Lari.Samples.Common` (`InMemoryDistributedLockService`, `ManualTimeProvider`, `ScriptedChatClient`, `AddLariSampleHost`), and for real mode only `Lari.AI.Distribution.Redis` and `Lari.AI.Persistence.MongoDB`.

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs no key, no network and no container. Real mode needs a Redis and a MongoDB you provide.

## Run

Windows PowerShell and Linux/macOS (bash), from the repository root:

```text
dotnet run --project Lari/Lari.Samples.ResilientRuns
dotnet run --project Lari/Lari.Samples.ResilientRuns -- --json
```

## Expected offline output

The smoke test asserts these lines (ids and times are never printed):

```text
LARI sample: Distributed and resilient runs
Mode: offline

== Step 2: Lease: two nodes try to process one run
node-b tried the same run: events 0, run store writes 0, checkpoint writes 0, events published 0, lease refused 1.
node-a finished the run: Completed, events 4, terminal events on the run 1.

== Step 3: Cancellation recorded by node-b ends the run on node-a
Run state: Cancelled. RunCancelled events: 1 (published by node-a).

== Step 4: Approval pause on node-a, approval and resume on node-b
node-a: WaitingForApproval after ApprovalRequested; the transcript is in the run's checkpoint (no chat session).
node-b resumed the run from the saved checkpoint: Completed, events 8.
Tool executions: 1. Answer: The report was issued.

== Step 5: node-a stops abruptly: the lease expires and recovery fails the run
Sweep on node-b before the lease expires: run is Running (its heartbeat is fresh, so it is not a candidate).
Sweep on node-b after the lease expired: run is Failed, RunFailed events published 1.
Dispatching the failed run again does nothing (events 0): the run is not resumed at an arbitrary step.
A new request on node-b: Completed.
Events node-a published for the run afterwards: 0. The run is still Failed; its checkpoint is unchanged.
Terminal events on the abandoned run: 1. Sequences strictly increase: True. Invariants hold: True.

== Step 6: Faults: failing stores and a failing bus, three invariants per run
event bus fails on a tool event: state Failed, terminal event RunFailed x1, sequences increase True, invariants hold True.
run store fails on the first completion: state Failed, terminal event RunFailed x1, sequences increase True, invariants hold True.
model stream throws: state Failed, terminal event RunFailed x1, sequences increase True, invariants hold True.
```

The abandoned-run step brings the stopped node back. Recovery took the lease with a higher fencing token, the shared bus refuses the old token, and the node stops by itself with `RunLeaseLostException`: it publishes nothing for the run and the invariants hold. An earlier version of this sample printed `Invariants hold: False` here on purpose, to show the missing fencing. See the findings in the guide.

## Real mode

Real mode runs the same scenarios (except the abandoned-run recovery, which needs the five real minutes of the lease) with Redis for the lease, the events, the cancellation flag and the step idempotency, and MongoDB for the runs and the checkpoints, in a database the run creates and drops. It writes to the infrastructure you name, so it needs `LARI_SAMPLE_CONFIRM_COST=1` even though nothing is paid. It was not run while this sample was written.

| Variable | Meaning |
| --- | --- |
| `LARI_SAMPLE_MODE=real` | Switches to real mode. |
| `LARI_SAMPLE_REDIS` | Required, no default: the Redis connection string. |
| `LARI_SAMPLE_MONGO` | Required, no default: the MongoDB connection string. |
| `LARI_SAMPLE_CONFIRM_COST=1` | Required: confirms that the run may write to that infrastructure. |

The repository's infrastructure chart or disposable containers provide both services; nothing here has a built-in endpoint. Both nodes are still in one process, so even real mode does not prove behavior across processes.

## How to extend

- Add an agent and a scenario in `Cluster.cs` and `ResilientRunsApp.cs`; keep the model gated with `GATE=name` in the system prompt when a run must stay in flight on one node.
- Add a fault row: `node.Probe.FailOnCall(nameof(IRunStore.XAsync), n)` or `FailOnPublish(type)`.
- Replace `SharedLayer.InMemory()` with your own durable implementations of the ports.
