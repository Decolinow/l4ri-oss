← [Examples](index.md) · [Documentation home](../README.md)

# Governed tools: hooks, approvals and budgets

This example shows how an agent is kept from doing harm and from spending without limit, on one scripted run. It is for adopters who need to answer "what stops the agent?": it shows tool risk and approvals, a second person for privileged calls, a denied caller, hooks, the placeholder trust boundary, a token budget, a managed API tool and a managed MCP server. It runs offline, with no key, no network and no HTTP route.

## What it shows

- [Tool risk and approval](../runtime/execution-loop.md#approval-flow): `ReadOnly`, `Write`, `Destructive` and `Privileged` tools; a `Destructive` or `Privileged` call waits for a person, the decision is taken once, and a rejection goes back to the model as the tool's result.
- The requester-versus-approver rule: the user who started a run cannot approve that run's privileged call. The runtime enforces it (`ApproveToolAsync` needs the approver's identity).
- Authorization of a caller without the permission: `ToolAuthorizationDenied`, and the tool does not run.
- [Access profiles](../administration/index.md#access-profiles): the sample's users hold either a custom profile built from permissions (`SampleAccess.SeedUserAsync`) or the built-in `viewer` profile (`BuiltInAccessProfiles.ViewerId`, which may start runs and run no tool). Step 6 prints what `IEffectiveAccessResolver` resolves for each user and shows the viewer denied.
- [Hooks](../runtime/hooks-and-placeholders.md): an agent hook and a global hook with a condition from the closed grammar, a bad condition refused at registration, command hooks left off.
- [Placeholders](../placeholders/index.md#trust-boundary): operator placeholders expand in the system prompt, not in user input or tool output.
- [Budgets](../core/billing-and-pricing.md#budgets): a token budget for one user, a `BudgetAlert`, then `BudgetExceeded` before a model call is made.
- Managed integrations: an API tool called through a fake HTTP handler with a secret header, and an MCP stdio server whose tools start disabled, privileged and approval-required until reviewed ([RAG guide](../rag/index.md#managed-mcp-servers)).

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

The scripted model (`Lari.Samples.Common`) reads a tag at the start of the user's message (`[refund]`, `[rotate]`, ...) and the number of tool results so far, and answers with the next step of that scenario, so one agent and one model serve every step.

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Core` | Tool, agent, budget, hook, placeholder and integration contracts. |
| `Lari.AI.Runtime` | The in-memory agent runtime, the tool pipeline, hooks, budgets and the managed integrations. |
| `Lari.Samples.Common` (not a package) | Scripted chat client and `AddLariSampleHost`. |
| `Lari.Samples.GovernedTools.McpServer` (sample project) | The MCP server started as a child process. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else, except that `dotnet` is on `PATH` for the MCP child process (the sample skips the MCP part and says so when the process cannot start).

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.GovernedTools
dotnet run --project Lari/Lari.Samples.GovernedTools -- --approver reject
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.GovernedTools
```

`--approver approve|reject` chooses the second person's decision on the refund; `--json` prints the tables as one JSON object. The library's MCP client writes nothing to standard error when it closes a server normally; a server that exits on its own is still reported.

## Expected output

An offline run prints these lines every time (the smoke test asserts them):

```text
LARI sample: Governed tools: hooks, approvals and budgets
Mode: offline

== Step 1: Tools and their risk
tool            risk         approval  permission
--------------  -----------  --------  ---------------------
lookup_order    ReadOnly     no        -
add_note        Write        no        sample.notes.write
refund_order    Destructive  yes       -
rotate_api_key  Privileged   yes       lari.tools.privileged

== Step 2: Read-only and write tools run at once
  ToolCallRequested: Model requested 1 tool call: lookup_order.
  ToolCallCompleted: Tool 'lookup_order' (call-m-1) completed.
  ToolCallRequested: Model requested 1 tool call: add_note.
  ToolCallCompleted: Tool 'add_note' (call-m-2) completed.
  RunCompleted: Run completed for agent 'ops-assistant'.
tools that ran: lookup_order:ORD-1001, add_note:ORD-1001

== Step 3: Destructive tool: approval (approved by approver-1)
  ToolCallRequested: Model requested 1 tool call: refund_order.
  ApprovalRequested: Tool 'refund_order' (call-r-1) requires manual approval.
approval requested: {"orderId":"ORD-1001","reason":"damaged item"}
refund_order has run 0 time(s) so far
  ToolCallRequested: Model requested 1 tool call: refund_order.
  ToolCallCompleted: Tool 'refund_order' (call-r-1) completed.
  RunCompleted: Run completed for agent 'ops-assistant'.
refund_order has run 1 time(s) after the decision
the same decision again: refused (InvalidOperationException: Tool call 'call-r-1' is not awaiting a decision.)

== Step 4: Privileged tool: the requester cannot approve it
  ToolCallRequested: Model requested 1 tool call: rotate_api_key.
  ApprovalRequested: Tool 'rotate_api_key' (call-k-1) requires manual approval.
operator-1 (the requester) approves: refused (InvalidOperationException: Tool call 'call-k-1' is privileged and cannot be approved by the user who requested the run.)
rotate_api_key has run 0 time(s) so far
approver-1 approves: rotate_api_key has run 1 time(s)
(the check is in the runtime: ApproveToolAsync needs the approver's identity and refuses the requester)

== Step 5: A caller without the permission
  ToolCallRequested: Model requested 1 tool call: rotate_api_key.
  ToolAuthorizationDenied: Tool 'rotate_api_key' is not enabled for agent 'ops-assistant' in this run.
  RunCompleted: Run completed for agent 'ops-assistant'.
rotate_api_key has run 1 time(s) in total (the denied call did not run)

== Step 6: Access profiles: who may do what
User        Built-in role   tools.execute  tools.privileged
----------  --------------  -------------  ----------------
operator-1  custom profile  yes            yes
approver-1  custom profile  yes            yes
analyst-1   custom profile  no             no
viewer-1    Viewer          no             no
  ToolCallRequested: Model requested 1 tool call: rotate_api_key.
  ToolAuthorizationDenied: Tool 'rotate_api_key' is not enabled for agent 'ops-assistant' in this run.
  RunCompleted: Run completed for agent 'ops-assistant'.
The built-in viewer profile runs no tool: rotate_api_key has run 1 time(s) in total.

== Step 7: Hooks
agent hook 'finance-after-refund' (tool == 'refund_order' and type == 'ToolCallCompleted' and not message contains 'rejected'):
  notify_finance ran 1 time(s); the matrix run did not trigger it
  (a rejected call also ends with ToolCallCompleted, so the condition leaves out the rejection message)
global hook 'audit-on-complete': audit_log ran 1 time(s) in one more run; notify_finance still 1
a condition outside the grammar: refused (ArgumentException: Hook 'broken' has an invalid condition. Syntax error at position 6: unexpected character '='. (Parameter 'hook'))
command hooks (BashCommand, Script) stay off: the allowlist is empty by default

== Step 8: Placeholders
system prompt as sent : You are the operations assistant for Example Co in tenant sample-tenant. Approval granted for this call: false.
user input as sent    : [placeholders] tell me about ${{company}} and sample-tenant
tool result as sent   : Order ORD-PH: note says contact ${{company}}.
operator placeholders expand in the system prompt only; user text and tool output stay literal

== Step 9: Budget
a token budget of 500 for budget-user-1, alert at 30%
attempt 1: 3 model call(s), events: ModelRequestStarted ModelRequestStarted RunCompleted
           tokens recorded for the user: 184 of 500
attempt 2: 2 model call(s), events: BudgetAlert ModelRequestStarted ModelRequestStarted BudgetExceeded
           tokens recorded for the user: 291 of 500
           2 call(s) reached the model; the next one was refused before it was sent

== Step 10: Managed API tool and MCP server
managed API tool 'Orders API': header Authorization = *****************************ey}}
MCP tools right after discovery:
tool                 enabled  risk        approval
-------------------  -------  ----------  --------
get_warehouse_stock  no       Privileged  yes
reserve_stock        no       Privileged  yes
reviewed: get_warehouse_stock is now enabled with risk Write and no approval; reserve_stock stays disabled
API tool result as the model saw it: status 200, body {"orderId":"ORD-1001","status":"shipped"}
the fake orders handler received: GET /api/orders/ORD-1001
MCP tool result as the model saw it: [{"type":"text","text":"Item SKU-7: 12 units in stock."}]
```

With `--approver reject`, step 3 ends with `ToolCallCompleted: Tool call 'refund_order' (call-r-1) was rejected by the reviewer: not covered by the policy`, `refund_order` has run 0 times, and `notify_finance` is never called.

How to read it:

- **Approval.** The run pauses with one `ApprovalRequested` event that carries the call id and the arguments, so the approver sees what will run. `ApproveToolAsync` records who decided; the call runs on resume, and the same decision cannot be used twice.
- **Requester versus approver.** `rotate_api_key` is `Privileged`. The operator can ask for it (it has the permission) but cannot approve its own run's call: the runtime refuses and nothing runs. A second identity with `lari.tools.privileged` approves it. Over HTTP the approvals routes and the run hub add a permission check on top; here the runtime rule alone is shown.
- **Denied caller.** The analyst has no `lari.tools.privileged`; the model's request for the tool ends in `ToolAuthorizationDenied` and the tool does not run. The library's message reads "is not enabled for agent ... in this run" (the tool exposure policy filters tools the caller may not use, so the call is refused before execution).
- **Hooks.** A rejected call also ends with a `ToolCallCompleted` event, so a naive condition would notify finance about a refund that never happened; the sample's condition excludes the rejection message. Hook tools must not need approval (nobody is there to approve), which is why `notify_finance` is a `Write` tool. Command hooks (`BashCommand`, `Script`) stay off: the allowlist is empty by default.
- **Placeholders.** `${{company}}` (an operator placeholder of the tenant) expands in the system prompt only. In the user's text and in the tool's result it stays literal; run-context names such as `${{tenantId}}` do expand in user text, as the [trust table](../placeholders/index.md#trust-boundary) says.
- **Budget.** The user's budget is 500 tokens with an alert at 30%. The first attempt records 184 tokens. The second shows `BudgetAlert` at the start, makes two model calls, and the runtime refuses the third before it is sent (it reserves the estimated size of the call first: the messages, the tool schemas and the output limit of the agent, 50 tokens here; an agent without a limit is counted with the reserved output of its context budget, thousands of tokens, so a small budget needs `MaxOutputTokens`), ending the run with `BudgetExceeded`. The scripted model reports deterministic usage, so the numbers are stable.
- **Managed API tool.** Its header is stored as a template `Bearer ${{secret:orders-api-key}}`. The secret is decrypted only when the request is built; the fake handler receives it (a test asserts that) and no printed line contains it. The example prints the header through the library's masking helper (`ApiToolHeaderMasking`), which hides all but the last four characters of a sensitive header.
- **MCP.** After discovery both tools are disabled, `Privileged` and approval-required. The sample reviews one tool (`get_warehouse_stock`, enabled, `Write`, no approval) and the other stays off.

## Real mode

There is none. The point of the example is that the same governance decisions come out every time, which needs the scripted model; `LARI_SAMPLE_MODE=real` prints that and exits with code 2.

### Use a real model

To try the same controls with a real model, compose your own host as the [reference host](../web/host-api.md) does and pass your chat client as `SampleOptions.ChatClient` (or register an `IChatClientProvider` under the agent's `ChatClientName`). The model, not a script, then decides which tools to call, so the printed lines differ and the run costs money. Keep a key out of files and command lines: enter it with the secure prompt of [live provider tests](../operations/live-provider-tests.md) (`Read-Host -AsSecureString`) and read it from an environment variable of that terminal. Tool arguments and results go to the provider.

## Extension points

- Tools: a class with `[LariTool("name", Risk = ..., RequiredPermissions = [...])]` methods registered in `InMemoryToolRegistry`.
- Hooks: `AgentDefinition.Hooks` or `IHookService.RegisterGlobalHook`, with a [condition](../runtime/hooks-and-placeholders.md#hook-conditions).
- Approvals over HTTP: the approvals routes and the run hub ([host API](../web/host-api.md)); see the [event streaming example](event-streaming.md) for the hub.
- Budgets: `IBudgetStore` with `Currency` or `Tokens` limits per tenant, user or agent.
- Managed tools: `IIntegrationManagementService`; the admin routes in [framework features](framework-features.md#managed-api-tools).

## Findings and limits

- The requester-versus-approver rule is enforced in the runtime (`ApproveToolAsync` with `decidedBy`), and the web layer adds the permission check; the example shows the runtime rule only.
- A `ToolCallCompleted` event is also published for a rejected call. A hook that means "the tool ran" must exclude that message.
- Out of scope: the admin HTTP API and UI, command hooks, durable approvals across a restart and real third-party MCP servers.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| "MCP discovery failed" | The `dotnet` command could not be started from this process; put `dotnet` on `PATH`. The rest of the example still runs. |
| `refund_order` never asks for approval | Its risk must be `Destructive` or `Privileged`, or `RequiresApproval` set. |
| A hook does nothing | Check the condition against the [grammar](../runtime/hooks-and-placeholders.md#hook-conditions); a hook tool that needs approval is refused. |
| A placeholder stays literal | Operator placeholders expand only in operator text (system prompt, integration templates). |

## Related documentation

- [Hooks and placeholders](../runtime/hooks-and-placeholders.md), [placeholders](../placeholders/index.md), [execution loop](../runtime/execution-loop.md) and [billing and pricing](../core/billing-and-pricing.md).
- [Sample template](sample-template.md) and [example index](index.md).
