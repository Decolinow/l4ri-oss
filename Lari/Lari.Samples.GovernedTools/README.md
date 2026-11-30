# Lari.Samples.GovernedTools

Governed tools, offline: one console process shows how an agent is kept safe and kept inside a budget. A scripted agent `ops-assistant` uses four tools of different risk, and the same run shows approvals, a requester-versus-approver rule, a denied caller, hooks, the placeholder trust boundary, a token budget, a managed API tool and a managed MCP server. The full guide is [docs/examples/governed-tools.md](../../docs/examples/governed-tools.md).

Offline by default: no key, no network, no container. There is no HTTP route; the example calls `IAgentRuntime` directly. The MCP server is a small child process of this repository (`Lari.Samples.GovernedTools.McpServer`).

## Architecture

```mermaid
flowchart TD
    A["Scripted agent run"] --> T{"Tool risk and policy"}
    T -->|"ReadOnly, Write"| X["Execute"]
    T -->|"Destructive, Privileged"| W["WaitingForApproval"]
    T -->|"Caller lacks permission"| D["ToolAuthorizationDenied"]
    W -->|"approve (not the requester, for Privileged)"| X
    W -->|"reject"| R["Rejection result to the model"]
    X --> H["Hooks on events"]
    A --> B{"Budget check per model call"}
    B -->|"over the limit"| BE["BudgetExceeded"]
    X --> M["Managed API tool (fake HTTP handler)"]
    X --> P["Managed MCP tool (stdio child process)"]
```

## Packages used

`Lari.AI.Core`, `Lari.AI.Runtime` and `Lari.Samples.Common` (scripted model, `AddLariSampleHost`). The MCP server project has no package dependencies.

## Prerequisites

The .NET SDK in `global.json`. The MCP part starts `dotnet <server dll>` as a child process, so `dotnet` must be on `PATH` (it is when you run the sample with `dotnet run`). If the process cannot start, the sample says so and skips the MCP part.

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.GovernedTools
dotnet run --project Lari/Lari.Samples.GovernedTools -- --approver reject
dotnet run --project Lari/Lari.Samples.GovernedTools -- --json
```

Linux/macOS (bash): the same commands.

`--approver approve|reject` (default `approve`) chooses what the second person decides on the refund. `--json` prints one JSON object of the tables instead of the text.

The MCP client of the library writes nothing to standard error when it closes a server normally; a server that exits on its own is still reported there when no logger is supplied.

## Expected output (offline)

The same lines on every run (ids and timestamps are not printed). The full listing is in the guide; its main lines are:

```text
LARI sample: Governed tools: hooks, approvals and budgets
Mode: offline

== Step 1: Tools and their risk
tool            risk         approval  permission
lookup_order    ReadOnly     no        -
add_note        Write        no        sample.notes.write
refund_order    Destructive  yes       -
rotate_api_key  Privileged   yes       lari.tools.privileged

== Step 3: Destructive tool: approval (approved by approver-1)
  ApprovalRequested: Tool 'refund_order' (call-r-1) requires manual approval.
approval requested: {"orderId":"ORD-1001","reason":"damaged item"}
refund_order has run 0 time(s) so far
refund_order has run 1 time(s) after the decision
the same decision again: refused (InvalidOperationException: Tool call 'call-r-1' is not awaiting a decision.)

== Step 4: Privileged tool: the requester cannot approve it
operator-1 (the requester) approves: refused (InvalidOperationException: Tool call 'call-k-1' is privileged and cannot be approved by the user who requested the run.)

== Step 6: Access profiles: who may do what
User        Built-in role   tools.execute  tools.privileged
----------  --------------  -------------  ----------------
operator-1  custom profile  yes            yes
approver-1  custom profile  yes            yes
analyst-1   custom profile  no             no
viewer-1    Viewer          no             no

== Step 9: Budget
attempt 2: 2 model call(s), events: BudgetAlert ModelRequestStarted ModelRequestStarted BudgetExceeded
           2 call(s) reached the model; the next one was refused before it was sent
```

## Real mode

There is none. The example's point is that the same governance decisions come out every time, which needs the scripted model; `LARI_SAMPLE_MODE=real` prints that and exits with code 2. To try the controls with a real model, build your own host as the reference host does and register a chat client under the name your agent uses (see "Use a real model" in the guide); keep a key out of files and command lines (secure prompt pattern of [live provider tests](../../docs/operations/live-provider-tests.md)). A real model chooses its own calls, so the printed lines will differ and a real run costs money.

## How to extend

- A tool of your own: a class with `[LariTool("name", Risk = ToolRisk.Write, RequiredPermissions = [...])]` methods, registered with `InMemoryToolRegistry.RegisterAsync`. A `Destructive` or `Privileged` risk needs approval by default.
- A hook: an `AgentHookDefinition` on the agent (or `IHookService.RegisterGlobalHook`) with a `Condition` from the [closed grammar](../../docs/runtime/hooks-and-placeholders.md#hook-conditions). Hook tools must not need approval.
- A different approver: any identity that is not the run's requester can approve a privileged call; the runtime reads the requester from the run.
- A different budget: `LariBudget` with `Currency` or `Tokens`, per tenant, user or agent.
