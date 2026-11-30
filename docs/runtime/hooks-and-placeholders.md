← [Runtime](index.md) · [Documentation home](../README.md)

# Hooks & Placeholders

The event-driven hook engine of the runtime, and where it meets placeholder substitution.

## Hooks and automation

An event-driven automation engine that reacts to any
[`AgentRunEvent`](../core/agents-and-runs.md#run-events).

### Capabilities

- **ExecuteTool**: Calls a registered tool (local, API, or MCP) with parameters.
- **BashCommand / Script**: Dispatches a host-configured shell command. The action target is an allowlist key, not shell text; the default allowlist is empty, so both actions are refused until the host supplies commands. Both enum values use the same command execution path. A command hook runs only for a tenant listed in `Runtime:Hooks:CommandHookTenants` (see [Authoring hooks through the admin API](#authoring-hooks-through-the-admin-api)).

### Scope

- **Global hooks**: Registered via `IHookService.RegisterGlobalHook`, apply to all agents. `AddLariCoreAgentSupportServices()` registers `DefaultHookService` and `DefaultHookExecutor` (`TryAdd`, so a host can replace either).
- **Agent hooks**: Defined in [`AgentDefinition.Hooks`](../core/agents-and-runs.md#agentdefinition), apply to that agent only. They are set by code that builds the `AgentDefinition` (a module, a seed or the host) or by a tenant administrator through the `hooks` field of `/api/admin/agents` (see [Authoring hooks through the admin API](#authoring-hooks-through-the-admin-api)). Global hooks cannot be set over HTTP, and system-shared agents cannot be edited there.

### Implementation

- `DefaultHookService`: Matches events to hooks by `AgentRunEventType` and the optional [`Condition`](#hook-conditions).
- `DefaultHookExecutor`: Dispatches to the appropriate handler (tool invocation, bash, script).

### Hook conditions

`AgentHookDefinition.Condition` is an optional filter written in a small closed
grammar (`HookConditionEvaluator` in `Lari.AI.Runtime`). There is no scripting
and no regular expression. An empty or whitespace condition runs the hook for
every event of its type.

- **Fields** (case-insensitive names): `message` (the event message), `agent`
  (the agent name), `type` (the event type name, for example `ToolCallCompleted`)
  and `tool` (the tool name when the event data is a tool payload that carries
  `toolName`; empty otherwise). No other part of the event data can be read.
- **Operators**: `==`, `!=`, `contains`, `startswith`, `endswith`. Comparison is
  ordinal and case-insensitive. The right-hand side is a single- or
  double-quoted literal; a doubled quote character stands for one quote
  character, and there are no other escapes.
- **Combinators**: `and`, `or`, `not` and parentheses. `not` binds tighter than
  `and`, and `and` tighter than `or`.
- **Limits**: 512 characters, 8 comparisons, parentheses nested 4 deep.

```text
tool == 'search_documents' and message contains 'error'
not (agent == 'billing')
type == 'toolcallcompleted' or message startswith 'Tool'
```

Anything else (an unknown field or operator, an unterminated literal, a value
over a limit) is a syntax error. `HookConditionEvaluator.TryParse` and
`HookConditionEvaluator.Validate` check a condition at definition time, and
`RegisterGlobalHook` throws `ArgumentException` for a condition that does not
parse. A condition that fails to parse when an event is processed (for example
on an agent saved earlier) fails closed: the hook does not run, a warning with
the hook name and the parse error is logged, and the other hooks and the run
are unaffected. Parsed conditions are cached per condition string (at most 256).

Before this grammar existed, a non-empty condition ran the hook on every event.
Review stored conditions: one that is now invalid silently stops the hook.
Treat a condition as a filter on when a hook runs, not as an authorization or
safety check.

An `ExecuteTool` hook calls its tool through the tool-call pipeline (`IToolCallPipeline`), like a model-requested call.
A hook that names an unknown tool does nothing, a hook the caller may not run throws, and a hook tool that needs approval
(`RequiresApproval`, or a `Destructive` or `Privileged` risk) is refused with an `InvalidOperationException` and is not
run: nobody is there to approve it. The tool has the per-tool time limit (`RuntimeLimits.MaxIndividualToolDuration`).
A tool that runs but returns an error result (`IsError`, for example `get_random_number` with `min` not below `max`, or a tool that
raises its own `ToolExecutionException`) is a failed hook: the executor throws, so the hook is reported as `HookFailed` and the run is
not changed. Only an unknown tool stays a silent no-op (`HookCompleted`).

A hook runs after the event was published and before the event-emitting call
returns. A regular hook failure (a tool error, a refused command, an approval
requirement) is logged as a warning naming the hook, the hook is skipped, the
other hooks on the same event still run, and the run is not changed. Caller
cancellation still cancels the run.

Global hooks run first, followed by the current agent's hooks, in event order.
`InMemoryAgentRuntime` cancels the hook token after 10 seconds by default (the
`hookTimeout` constructor argument changes this). This is cooperative
cancellation, not a hard wall-clock limit for a custom hook that ignores its
token; such a hook can still block the event-emitting call. The default command
executor propagates cancellation into tool calls and terminates an allowlisted
child process. Its command timeout defaults to 30 seconds, while the runtime
hook timeout normally cancels it first. The same internal timeout applies to a
terminal event, which is published without a caller token.

### The `ApprovalDecided` trigger

A person's approval or rejection of a tool call is the run event `ApprovalDecided`, published by the approval route (the hub, the REST routes or the CLI route) on whichever replica took the decision. A hook bound to `ApprovalDecided` runs when the run **resumes** after the decision, on the replica that resumes it, because only that replica holds the run's agent definition and execution context. It runs once per decision (the resume consumes the decision), and the decision alone, before the resume, runs no hook. The event handed to the hook and its condition carries the same `data` as the published event plus `toolName`, so `tool == 'send_email'` and `message contains 'rejected'` both work (`message` is `Tool call <id> approved.` or `Tool call <id> rejected.`). The hook events (`HookStarted`, `HookCompleted`, `HookFailed`) are reported on the run's stream as for any other trigger. A run that is never resumed (a deleted run, or an agent removed while it waited) never runs the hook.

### Hook run events

Each hook that matches an event reports its own run on the run's event stream, so a hook is visible in the trace and the API and a failure is more than a log line:

| Event | When | `data` |
| --- | --- | --- |
| `HookStarted` | The hook's condition matched and the executor is about to run it | `hookName`, `scope` (`global` or `agent`), `triggerEventType`, `actionType`, `target` |
| `HookCompleted` | The hook returned without error | the same plus `durationMs` and `outcome` = `completed` |
| `HookFailed` | The hook threw (a tool that returned an error result, a tool error, a refused command, an approval requirement, a command exit code or time limit), or was cancelled | the same plus `durationMs`, `outcome` = `failed` or `cancelled` and `error` |

- **Order.** The events are numbered from the run's own sequence counter and published right after the event that triggered the hook, in the order the hooks run (global first). A hook that matches no condition emits nothing. A hook that names an unknown tool does nothing and reports `HookCompleted`.
- **Safe data.** `target` is the tool name or the command id. The events never carry the command text, the hook's arguments or the tool result. `error` is the failure message with secrets masked and cut to 200 characters; for a command hook only its first sentence is shown (for example `Hook command failed with exit code 3.`), because the command's own error output can hold data. The full text stays in the warning log.
- **No effect on the run.** A failing hook still only skips (the warning log is unchanged), and reporting never throws: a failure to publish a hook event is logged and ignored. The 10 second hook time limit and cooperative cancellation work as before; a hook cut short is reported as `HookFailed` with the outcome `cancelled`, then the cancellation ends the pass as before.
- **No recursion.** `Hook*` events do not trigger hooks, in the runtime and in `DefaultHookService`, and `POST`/`PUT /api/admin/agents` rejects a hook whose `eventType` is `HookStarted`, `HookCompleted` or `HookFailed` with `400`. The hook editor does not offer them.
- **Delegated runs.** A hook of a delegated child run is reported on the child's own stream and also on the root run's stream (`runId` = the root, `sourceRunId` = the child, on the root's sequence), like the child's other events, so the events API and the run trace of the root show it.
- **After the terminal event.** A hook of `RunCompleted`, `RunFailed` or `RunCancelled` reports after it. The durable history has these events; a live subscriber that closes on the terminal event may not see them.
- **Metric.** `lari.hook.executions` counts each finished hook, tagged by `outcome` (`completed`, `failed`, `cancelled`) and `action` (`ExecuteTool`, `BashCommand`, `Script`); see [observability](../observability/index.md#runtime-instruments).
- **Custom services.** A host that replaces `IHookService` gets the sink through the new default interface member `ProcessEventAsync(context, event, IHookRunEventSink?, cancellationToken)`; an implementation that does not override it keeps working and reports nothing.

The run trace shows these events as compact rows (see [Frontend](../frontend/index.md)).

For `BashCommand` and `Script`, the host maps an operator-chosen ID to the
actual command in `HookCommandAllowlist`. The default allowlist is empty. On
Windows the mapped command runs through `cmd.exe`; on other platforms it runs
through `/bin/bash`. Agent data cannot supply the command text directly.

### Authoring hooks through the admin API

A tenant administrator sets an agent's hooks with the optional `hooks` list of
`POST /api/admin/agents` and `PUT /api/admin/agents/{id}`; the field rules,
limits and error codes are in the [API reference](../api/index.md#hooks-on-an-agent).
In short:

- Every action type is available. `ExecuteTool` hooks grant no new right: the
  tool pipeline applies tenant and caller authorization, tool visibility, the
  approval refusal and the per-tool limit at run time, exactly as for a hook
  defined by code, so any tenant administrator may author them. A tool that needs
  approval is refused at save time.
- `OutputDeltaProduced` and `ReasoningDeltaProduced` are rejected, because the
  runtime publishes them once per streamed chunk and an authored hook would run
  once per chunk. Code-defined hooks can still use them.
- A condition must parse with the [grammar above](#hook-conditions); the parse
  error is returned and nothing is stored.
- `BashCommand` and `Script` are opt-in twice because they run operator-owned
  shell text with the host process's rights and the allowlist is global, not per
  tenant. The host registers a `HookCommandAllowlist` singleton in DI (command id
  to command text; there is no HTTP route to edit it), and the tenant must be
  listed in `Runtime:Hooks:CommandHookTenants` (an array of tenant ids, default
  empty). A command hook for an unlisted tenant is `403` at save time, and at
  run time `DefaultHookExecutor` refuses it for a tenant that was removed from
  the list afterwards (the hook is skipped with a warning, other hooks and the
  run continue). The request, the stored hook, responses, events and logs carry
  the command id only, never the command text. `GET /api/admin/hook-commands`
  returns `{ allowed, commands: [{ id }] }` for the caller's tenant.
- Not editable over HTTP: global hooks, the allowlist, per-tenant allowlists and
  hooks of system-shared agents.

**Hosts that register a `HookCommandAllowlist` themselves:**
the executor also requires the run's tenant in
`Runtime:Hooks:CommandHookTenants` before it runs a command hook, including
hooks defined by code. A host that builds `DefaultHookExecutor` itself without
`HookAuthoringOptions` applies no tenant check.

Any event, including `BudgetExceeded`, `ToolCallCompleted`, or `RunFailed`,
can trigger automated recovery or notification workflows. See [Core: Tools,
Hooks & Placeholders](../core/tools-hooks-placeholders.md#hooks-and-automation)
for the `AgentHookDefinition`/`HookAction` domain types these run against.

## Placeholders

Placeholder (`${{name}}`) substitution is a separate capability with its own guide: the
three surfaces (system prompt, user input, tool results), the reserved system names, the
`Fixed`/`EnvironmentVariable`/`ToolResult` sources, the `prompt:`, `secret:` and `module:`
namespaces, the trust boundary, per-run caching and the admin API are all documented in
[Placeholders](../placeholders/index.md). This page covers only the hook engine above. Placeholders
and hooks meet in two places: a hook of type `ExecuteTool` goes through the same tool-call
pipeline as a `ToolResult` placeholder, and both refuse a tool that needs approval because
nobody is there to approve it.

## See also

- [Governed tools example](../examples/governed-tools.md) — a runnable offline example of hooks, placeholders, approvals and budgets
- [Execution Loop](execution-loop.md) — where in the loop hooks fire and placeholders resolve
- [Placeholders](../placeholders/index.md) — the complete placeholder guide
- [Core: Tools, Hooks & Placeholders](../core/tools-hooks-placeholders.md) — the domain types
