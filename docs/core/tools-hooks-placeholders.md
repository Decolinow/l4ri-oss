← [Core](index.md) · [Documentation home](../README.md)

# Tools, Hooks & Placeholders

Tool discovery/invocation contracts, hook definitions, and the placeholder
domain type. Namespaces: `Lari.AI.Core.Tools.Domain`, `Lari.AI.Core.Tools.Ports`.

## Tool system

### `ToolDescriptor`

Metadata describing a tool for model discovery and authorization.

```csharp
public sealed record ToolDescriptor(
    string Name, string Description,
    IReadOnlyList<ToolParameterDescriptor> Parameters)
{
    public string? Annotation { get; init; }
    public ToolRisk Risk { get; init; } = ToolRisk.ReadOnly;
    public bool RequiresApproval { get; init; }
    public bool EffectiveRequiresApproval =>
        RequiresApproval || Risk is ToolRisk.Destructive or ToolRisk.Privileged;
    public ToolExecutionMode ExecutionMode { get; init; } = ToolExecutionMode.Inline;
    public bool IsIdempotent { get; init; }
    public bool IsRetrySafe => IsIdempotent || Risk == ToolRisk.ReadOnly;
    public bool IsPolling { get; init; }
    public bool IsParallelSafe { get; init; } = true;
    public TimeSpan? Timeout { get; init; }
    public IReadOnlyList<string> RequiredRoles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RequiredPermissions { get; init; } = Array.Empty<string>();
    public string? OwnerModule { get; init; }
    public string? InputSchemaJson { get; init; }
    public int? MaxConcurrency { get; init; }
    public int? MaxCallsPerMinute { get; init; }
    public int? MaxOutputLines { get; init; }
    public int? MaxOutputCharacters { get; init; }
}
```

`Annotation` is an optional short, human-readable template shown by clients while the tool runs (for example
`Reading file ${filePath}` on `read_file`); the runtime copies it into the `annotation` key of the tool-call event data and
does not interpret it; see [Activity annotation](#activity-annotation). `InputSchemaJson` is a JSON Schema (object) for the arguments, kept as text so that records still compare by value and
stored agent definitions that embed a descriptor stay readable. When it is `null`, consumers derive a schema from
`Parameters`, which stays populated for display. Descriptors stored before the property existed load with `null`.

Per-tool policy, all `null` (unlimited, or the runtime default) unless the tool sets it, and all settable on `[LariTool]` with
`0` meaning "not set":

- `Timeout` shortens the runtime's `MaxIndividualToolDuration` for this tool; it never lengthens it.
- `MaxConcurrency` and `MaxCallsPerMinute` limit calls per tool and per tenant. A call over a limit is refused at once with
  the retryable code `rate_limited` and does not use up the run's tool-call budget. Without Redis the limiter is per
  process (`InMemoryToolCallLimiter`): with several nodes the effective limit is the configured one multiplied by the node
  count. A host with Redis (`AddLariRedisDistribution`, or `AddLariRedisToolCallLimiter` alone) counts across every replica
  (`RedisToolCallLimiter`); while Redis does not answer, each replica counts for itself again.
- `MaxOutputLines` raises or lowers the 200 lines kept inline; `MaxOutputCharacters` can only lower the run's character
  budget, never raise it, because that budget protects the model's context window.

`ExecutionMode` is `Inline` (the default: the call runs inside the model turn) or `Background` (the call is recorded as a
durable background action and returns its id at once). A background tool always creates an action: when
`EffectiveRequiresApproval` is true it waits for a decision without pausing the run, otherwise the background executor runs it
right away. `IsIdempotent` (settable with `[LariTool(Idempotent = true)]`) declares that running the same call twice has the
same effect as once; together with a `ReadOnly` risk it makes the tool retry-safe (`IsRetrySafe`), the only kind a background
action retries. Everything about the mode is in [Background tools](../runtime/background-tools.md); managed API and MCP tools
set the mode with `executionMode` ([Execution mode](#execution-mode)), and a stored tool without the field is `Inline`.

`IToolOutputMaterializer` has a second `MaterializeAsync` overload taking `maxInlineLines`; its default implementation ignores
the line limit, so an existing implementation keeps compiling.

### `ToolParameterDescriptor`

```csharp
public sealed record ToolParameterDescriptor(
    string Name, string? Description, string TypeName,
    bool IsRequired, object? DefaultValue = null);
```

### `ToolInvocationContext`

Arguments plus authenticated tenant, user, session, and run metadata.

```csharp
public sealed record ToolInvocationContext(
    string ToolUseId, string ToolName, string Arguments,
    AgentRunId RunId, string TenantId)
{
    public string UserId { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    public bool ApprovalGranted { get; init; }
    public bool FromDeterministicPlan { get; init; }
    public string? ApprovedBy { get; init; }
    public string? ParentChatClientName { get; init; }
    public string? ParentModelId { get; init; }
}
```

`FromDeterministicPlan` is set by the runtime for a step of a deterministic tool plan. A delegated child run started
for such a step is itself `Deterministic`; for any other call the child runs in `Auto` mode.
`ApprovalGranted` and `ApprovedBy` carry the consumed approval decision to
the invoker; the requester is not substituted for the reviewer. `ApprovalGranted` is
exposed to templates as the reserved system placeholder `${{approvalGranted}}`: it is
declared in `PlaceholderValidation.SystemDefinitions` and `ReservedSystemNames`, so the
catalog endpoint lists it and a configured placeholder cannot reuse the name. The parent
provider fields let a delegated tool continue with the parent's selected route.

### `ToolInvocationResult`

```csharp
public sealed record ToolInvocationResult(
    string ToolUseId, string Response,
    bool IsError = false, bool IsParallel = false, string? ToolName = null)
{
    public string? ErrorCode { get; init; }
    public bool IsRetryable { get; init; }
    public string? StructuredContentJson { get; init; }
}
```

`ErrorCode` is a stable code (`ToolErrorCodes`: `tool_not_visible`, `invalid_arguments`, `authorization_denied`,
`approval_required`, `approval_rejected`, `rate_limited`, `timeout`, `tool_error`, `tool_failed`, `not_found`,
`access_denied`); it is `null` for a success. `IsRetryable` tells a caller that the same call may succeed later (a timeout, a rate limit, an HTTP 5xx). An MCP
server's `isError` and `structuredContent` arrive as `IsError`, `ErrorCode = tool_error` and `StructuredContentJson`; the
text for the model is always `Response`. The members are init properties, not positional parameters, so adding more
(such as citations) stays source-compatible.

### `ToolQuery`

```csharp
public sealed record ToolQuery
{
    public static readonly ToolQuery All = new();
    public IReadOnlyList<string>? Names { get; init; }
    public AgentId? AgentId { get; init; }
}
```

Agents are not exposed as tools: agent delegation is configured through
`AgentDefinition.DelegationTargets`.

### Attributes

```csharp
// Control model-visible name
[ToolName("my_tool")]
public string MyMethod() => "...";

// Full tool metadata (the name can also be positional: [LariTool("my_tool", Risk = ...)])
[LariTool(Name = "my_tool", Risk = ToolRisk.Write, RequiresApproval = true,
           RequiredRoles = ["Developer"], RequiredPermissions = ["lari.tools.execute"])]
public string MyMethod() => "...";
```

### Activity annotation

`ToolDescriptor.Annotation` is the label the chat shows while a tool runs. It is for people, not for the model (the model
sees `Description`). Write a short present-tense phrase; `${parameter}` placeholders are filled from the call's arguments
by the chat UI (`${filter.id}` reads inside an object argument; `{{name}}` is accepted too). A placeholder with no value
renders as nothing. When the descriptor has no annotation, or it renders empty, the chat shows `Using <humanized tool name>`.

| Tool kind | Where the annotation comes from |
| --- | --- |
| Built-in and reflection tools | `[LariTool(Annotation = "Reading file ${filePath}")]`. Required for every `[LariTool]` method in `Lari.AI.Runtime`: the reflection test `BuiltInToolAnnotationTests` fails when one has none or when a placeholder names no parameter of its method. |
| Managed API tools | `ApiToolRecord.Annotation`, set in the admin API (`annotation` on `POST`/`PUT /api/admin/integrations/api-tools`) or the "Activity label" field of the API tool dialog. On update an omitted or `null` `annotation` keeps the stored label and only an empty or blank string clears it (the console sends an empty string when the field is emptied). |
| Managed MCP tools | `ManagedMcpTool.Annotation`, set per tool with `PUT /api/admin/integrations/mcp-servers/{id}/tools/{name}` or the "Activity label" field of the tool card; an omitted or `null` `annotation` keeps the stored label and an empty or blank string clears it. Discovery keeps it, as it keeps `IsEnabled`, risk and permissions. |
| CLI workspace tools | Set in code by `CliWorkspaceToolGateway` (`Reading file ${path}`, `Listing folder ${path}`, `Writing file ${path}`, `Running command ${name}`). |
| Delegation tool | Set in code by the runtime: `Delegating to ${agent}`. |

For managed tools the value is trimmed, a blank value means none (`null`), and it is at most 200 characters
(`ToolAnnotationRules.MaxLength`). For an API tool every `${name}` must start with the exact (case-sensitive) name of one of the tool's parameters, otherwise the
request is `400`; MCP tool placeholders are not checked, because their parameters come from the server's schema. There is
no default text: an unset label falls back to the generic one.

`LariToolAttribute` (in `Lari.AI.Core.Tools.Ports`, `IToolRegistry.cs`) also sets `ExecutionMode`, `Idempotent` and `Polling`, as well as `Annotation`, `MaxConcurrency`,
`MaxCallsPerMinute`, `MaxOutputLines` and `MaxOutputCharacters` (`0` means not set). Discovery is opt-in: only a public method
carrying `[LariTool]` or `[ToolName]` becomes a tool.

**Polling tools.** The loop ends a run on the third identical call (same tool, same arguments, compared without regard to key order) in a row, with the stop reason `repeated_tool_call`; the second one runs with a note telling the model to try another approach. A tool the model is meant to call again and again while it waits for something to change (a job status, a queue length) declares `[LariTool(Polling = true)]` (`ToolDescriptor.IsPolling`): its calls are always run, never counted toward that stop, and they break the series of the call before them. The iteration and tool-call limits still apply, so a model that polls forever still ends. The mark is explicit per tool; a tool from a stored definition or an MCP server is not a polling tool.

Discovery: see [DI registration and tool discovery](../runtime/di-and-tool-discovery.md#tool-discovery).

`ToolInvocationContext` and `CancellationToken` parameters are injected by the runtime and omitted from model-visible schemas.

### Execution mode

| Tool kind | Where the mode comes from |
| --- | --- |
| Built-in and reflection tools | `[LariTool(ExecutionMode = ToolExecutionMode.Background, Idempotent = true)]`; the default is `Inline` |
| Managed API tools | `ApiToolRecord.ExecutionMode`, set with `executionMode` (`Inline` or `Background`) on `POST`/`PUT /api/admin/integrations/api-tools` or the "Execution" select of the API tool dialog |
| Managed MCP tools | `ManagedMcpTool.ExecutionMode`, set with `executionMode` on `PUT /api/admin/integrations/mcp-servers/{id}/tools/{name}` or the "Execution" select ("Run inline" / "Run in background") of the tool card; discovery keeps it |

An omitted or `null` `executionMode` keeps the stored mode on update and means `Inline` on create; a tool stored before the
field existed reads as `Inline` in every store. A background tool is recorded as a durable action instead of running in the
turn: [Background tools](../runtime/background-tools.md) states the rule for tools with and without approval, the guarantees
and the configuration. The built-in query tools `get_background_action` and `list_background_actions` are offered with the
first background tool of an agent.

### `ToolRisk` and approval

`ToolRisk` (`ReadOnly`, `Write`, `Destructive`, `Privileged`; summarized with the [run model enums](agents-and-runs.md#enums)) gates
whether a tool call requires human approval before executing — see the
[approval flow](../runtime/execution-loop.md#approval-flow) for the runtime
side of this. The effective gate is `RequiresApproval` or a `Destructive` /
`Privileged` risk level. Role and permission authorization is a separate
decision made before approval.

## Hooks and automation

### `AgentHookDefinition`

```csharp
public sealed record AgentHookDefinition(
    string Name, AgentRunEventType EventType,
    HookAction Action, bool IsEnabled = true,
    string? Condition = null);
```

### `HookAction`

```csharp
public sealed record HookAction(
    HookActionType Type, string Target,
    IReadOnlyDictionary<string, object>? Arguments = null);
```

### `HookActionType`

```csharp
public enum HookActionType { ExecuteTool, BashCommand, Script }
```

`Condition` is optional. When set it is evaluated against the triggering event
with a small grammar over the event message, agent name, event type and tool
name (`tool == 'search_documents' and message contains 'error'`); an invalid
condition fails closed (the hook is skipped). The grammar, limits and the
fail-closed rule are described in
[Hook conditions](../runtime/hooks-and-placeholders.md#hook-conditions).

Agent hooks can be set by code or through the admin API (`hooks` on `POST`/`PUT /api/admin/agents`): `Target` is a tool name or a host command id, `Arguments` are stored as plain values, shell text is never stored, and command hooks need a host allowlist and `Runtime:Hooks:CommandHookTenants`. See [Authoring hooks through the admin API](../runtime/hooks-and-placeholders.md#authoring-hooks-through-the-admin-api).

Any [run event](agents-and-runs.md#run-events) except the `Hook*` events can trigger a matching hook; the hook's own run is reported by `HookStarted`, `HookCompleted` and `HookFailed` events —
see the [hook engine](../runtime/hooks-and-placeholders.md) for how
`IHookService`/`IHookExecutor` match and dispatch these definitions.

## Placeholders

```csharp
public enum PlaceholderSourceKind { Fixed, EnvironmentVariable, ToolResult }

public sealed record PlaceholderDefinition
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public PlaceholderSourceKind Source { get; init; }
    public string? Value { get; init; }           // Fixed text or env var name
    public string? ToolName { get; init; }        // Tool to invoke for ToolResult
    public string ToolArguments { get; init; }    // JSON arguments for the tool
    public string? DefaultValue { get; init; }    // Fallback on resolution failure
    public string TenantId { get; init; }         // Empty = global
}
```

This page documents only the domain type. [Placeholders](../placeholders/index.md) is the complete guide: surfaces,
reserved names, trust boundary, how the runtime resolves and caches values, and the admin API.
`PlaceholderValidation`, `PlaceholderDescriptor`, `PlaceholderTrust`, `PlaceholderResolutionContext`, `IPlaceholderRegistry`,
`IPlaceholderResolver` and `IRuntimePlaceholderProvider` live in `Lari.AI.Core.Placeholders` and are described there.

## See also

- [Ports & Store Interfaces](ports-and-interfaces.md) — `IToolRegistry`, `IToolInvoker`, `IHookService`, `IHookExecutor`
- [Built-in tools](../runtime/built-in-tools.md) — the concrete tools the runtime registers
- [Composite tool pipeline](../runtime/di-and-tool-discovery.md#composite-tool-pipeline) — how local, API, and MCP tools are merged into one registry/invoker
