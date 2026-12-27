← [Core](index.md) · [Documentation home](../README.md)

# Agents & Runs

Identity types, the agent blueprint model, the run/execution model, and chat
sessions. Namespaces: `Lari.AI.Core.Agents.Domain`, `Lari.AI.Core.Runs.Domain`,
`Lari.AI.Core.Conversations.Domain`.

## Identity types

| Type | Purpose |
| --- | --- |
| `AgentId` | Unique identifier for an agent. Wraps a `Guid` (v7). Created via `AgentId.Create()`. |
| `AgentVersionId` | Versioned configuration stamp for an agent. Created via `AgentVersionId.Create()`. |
| `AgentRunId` | Unique identifier for a specific execution (run). Wraps a `Guid`. |

## Agent model

### `AgentDefinition`

The "blueprint" for an agent. Includes its prompt, model, tools, and governance settings.

```csharp
public sealed record AgentDefinition
{
    public required AgentId Id { get; init; }
    public required AgentVersionId VersionId { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string TenantId { get; init; } // Empty = system-shared
    public AgentKind Kind { get; init; } = AgentKind.Custom;
    public AgentDelegationMode DelegationMode { get; init; } = AgentDelegationMode.Explicit;
    public string? OwnerModule { get; init; }
    public string SystemPrompt { get; init; } = string.Empty;
    public string ExecutionKind { get; init; } = "lari"; // "lari", "claude-code", "codex" or "opencode"
    public string? ExecutionProfileId { get; init; }
    public string? ProviderConnectionId { get; init; }
    public string ChatClientName { get; init; } = string.Empty;
    public string ModelId { get; init; } = string.Empty;
    public float? Temperature { get; init; }
    public float? TopP { get; init; }
    public int? TopK { get; init; }
    public int? MaxOutputTokens { get; init; }
    public ReasoningEffort? ReasoningEffort { get; init; }   // null = send no reasoning request; both set through the admin API, see "Reasoning and delegation mode of an agent"
    public ReasoningOutput? ReasoningOutput { get; init; }
    public IReadOnlyDictionary<string, string>? ProviderOptions { get; init; } // per-agent overrides of the provider's agent-overridable parameters; see "Provider settings per agent" in the providers guide
    public AgentResponseSchema? ResponseSchema { get; init; } // null = free text; see "Structured output" in the execution loop guide
    public bool IsEnabled { get; init; } = true;
    public IReadOnlyList<AgentSkillBinding> SkillBindings { get; init; } = Array.Empty<AgentSkillBinding>();
    public IReadOnlyList<AgentSubagentDefinition> SubAgents { get; init; } = Array.Empty<AgentSubagentDefinition>();
    public IReadOnlyList<ToolDescriptor> Tools { get; init; } = Array.Empty<ToolDescriptor>();
    public IReadOnlyList<AgentId> DelegationTargets { get; init; } = Array.Empty<AgentId>();
    public bool AutoDelegateToAllAgents { get; init; }
    public bool AllowSelfDelegation { get; init; }              // see "Copies and continuation" in the execution loop
    public IReadOnlyList<string> SelfDelegationModels { get; init; }
    public bool AllowDelegationContinuation { get; init; }      // continue_delegation
    public bool AllowProblemReports { get; init; }              // report_problem in unattended runs
    public IReadOnlyList<string> KnowledgeBases { get; init; } = Array.Empty<string>();
    public IReadOnlyList<AgentHookDefinition> Hooks { get; init; } = Array.Empty<AgentHookDefinition>();
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public Guid? RagPolicyId { get; init; }
    public Guid? MemoryPolicyId { get; init; }
    public ToolRisk Risk { get; init; } = ToolRisk.ReadOnly;
    public bool RequiresApproval { get; init; }
    public IReadOnlyList<string> RequiredRoles { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RequiredProfiles { get; init; } = Array.Empty<string>();
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public string? SeedContentHash { get; init; }
}
```

`SeedContentHash` is the stamp a module puts on an agent it seeds. `AgentDefinitions.ComputeSeedContentHash` covers the name, description,
system prompt, skill keys, tags, risk, owner module, response schema and output cap, and returns a value that starts with a formula version
(`v2:`). `AgentDefinitions.MatchesItsSeed` tells whether a stored agent is still as its module left it. A stamp without the version prefix was
made before the response schema and the output cap were covered; it is checked with the formula that made it, so for such an agent a change of
only those two fields is not seen as an edit. A host that sets `MaxOutputTokens` or `ResponseSchema` on a seeded agent must stamp it after
setting them, or the agent counts as edited.

`ExecutionKind` selects the executor: `lari` (the default, and the value for records written before the field existed) runs the native model loop with `ChatClientName` and `ModelId`; the other kinds run an external [CLI agent](../runtime/cli-agents.md), which resolves its provider and model from `ExecutionProfileId`, `ProviderConnectionId` and `ModelId`.

`Tools` and `KnowledgeBases` are consumed by the [built-in tool
pipeline](../runtime/built-in-tools.md); `SkillBindings` opt the agent into
tenant-catalog skills, with an optional tool allowlist that can only narrow
each skill's own allowed tools. `Hooks` are matched by the [hook
engine](../runtime/hooks-and-placeholders.md); `RequiredRoles`/`RequiredProfiles`
are checked by [identity & authorization](budgets-memory-identity.md#identity-authentication-and-authorization).
The default agent access policy requires an enabled agent in the caller's
tenant; when either requirement list is populated it also requires an active
profile, a match in each populated list (`RequiredRoles` against the names of the built-in profiles the user holds, `RequiredProfiles` against the ids of the profiles the user holds, built-in or custom), or the `administrator` profile. With
both lists empty, no profile check is added. See [Security](../security/index.md#tool-exposure-and-delegated-agent-access)
for the exposure modes and delegated-run behavior.

### `AgentSkillBinding`

```csharp
public sealed record AgentSkillBinding(string SkillKey)
{
    public bool IsEnabled { get; init; } = true;
    public IReadOnlyList<string>? ToolOverride { get; init; }
}
```

The binding points to a tenant-wide `SkillDefinition` by key. It controls
per-agent visibility; a non-empty `ToolOverride` intersects with the catalog
skill's `AllowedTools` and cannot add tools the skill does not allow. An empty
override behaves like no override.

### `AgentSubagentDefinition`

```csharp
public sealed record AgentSubagentDefinition(string Name, string Description)
{
    public string? SystemPrompt { get; init; }
    public IReadOnlyList<string> Tags { get; init; }
}
```

### `AgentExecutionContext`

Passed to hooks and executors, bundles the agent definition, request, run ID, and limits.

```csharp
public sealed record AgentExecutionContext(
    AgentDefinition Agent,
    AgentRunRequest Request,
    AgentRunId RunId,
    RuntimeLimits Limits)
{
    public IReadOnlyList<ChatMessageRecord> History { get; init; } = Array.Empty<ChatMessageRecord>();
    public AgentExecutionUsage? Usage { get; init; }
    public IAgentToolGateway? ToolGateway { get; init; }
}
```

### `AgentDefinitions` (static helper)

```csharp
var agent = AgentDefinitions.CreateDefault(
    name: "assistant",
    description: "A helpful assistant",
    systemPrompt: "...",
    tools: [...],
    chatClientName: "OpenRouter",
    modelId: "anthropic/claude-3.5-sonnet");
```

### Host-defined agents and tenant overrides

An agent is **defined by the host** when its `TenantId` is empty: a system-shared definition visible to every tenant (the built-in `DefaultAgent`, agents a host registers with `AgentDefinitions.CreateDefault`, samples). Every other agent is owned by a tenant, including the module-seeded agents (those can be reset to their module default, see `ModuleAgentCustomizationService`).

A host agent is not read-only. The host definition stays the source of defaults and a tenant administrator customizes it per tenant:

- **Override, not copy.** `AgentOverride` (`Lari.AI.Core.Agents.Domain`, stored by `IAgentOverrideStore`: in memory, MongoDB `agent_overrides`, PostgreSQL `lari_agent_overrides`) is a **field-level patch**: field name to the JSON of the changed value, plus a revision, who saved it and when. Only fields that differ from the host definition are stored, so a later host change to a field nobody customized still reaches every tenant. An edit that leaves nothing different removes the override.
- **Effective agent.** `AgentOverlayRegistry` is the outermost `IAgentRegistry`: for a tenant it returns the host definition merged with that tenant's override (`AgentOverrideMerger.Apply`), for another tenant or a caller without a tenant the host definition. The merge happens at read time, so an edit or a reset applies to the next run with no cache to invalidate; a run that is executing keeps the definition object it started with. The effective agent has its own `VersionId` (derived from the host version and the override revision), which a run records. A run that resumes after the override changed (for example waiting for an approval) finds its recorded version gone and resumes on the current effective definition; a host version that was stored is returned exactly.
- **Overridable fields:** `description`, `systemPrompt`, the execution and provider fields (`executionKind`, `executionProfileId`, `providerConnectionId`, `chatClientName`, `modelId`, `providerOptions`), the model parameters (`temperature`, `topP`, `topK`, `maxOutputTokens`, `reasoningEffort`, `reasoningOutput`, `responseSchema`), the reserve models (`fallbackModels`), `isEnabled`, `hooks`, `toolNames`, `skillBindings`, `delegationTargetIds`, `knowledgeBases`, `tags`, `ragPolicyId`, `memoryPolicyId`, and the governance fields `risk`, `requiresApproval`, `requiredRoles`, `requiredProfiles`. The id, the tenant, the **name** (agents are found by name), the kind, the owner module and the delegation mode always come from the host. Governance fields are overridable like on a tenant agent: the person editing already administers the tenant.
- **Disable, not delete.** A host agent cannot be deleted (`409`); `isEnabled` is overridable, so it is disabled with an override and enabled again by resetting.
- **Reset to default.** `DELETE /api/admin/agents/{id}/override` removes the override (audited as `AgentOverrideReset`; the edit is `AgentOverrideSet`).
- **Tenant isolation.** The store is keyed by tenant and agent; one tenant never reads, changes or resets another tenant's override.
- **Library hosts.** `AddLariModuleGatedRegistries` composes the overlay and registers an in-memory store when no durable one is registered. A host that wires its own registry without it has plain, unmerged host agents.

**Automatic provider of the DefaultAgent.** `DefaultAgentOptions.ChatClientName` empty makes the DefaultAgent automatic: when a run starts for it (and no caller override or deterministic mode is requested), `IDefaultAgentProviderResolver` (`DefaultAgentProviderResolver`) picks the first module of `DefaultAgent:ProviderPreference` that is enabled for the tenant and fully configured, and the run records that provider and model (`ResolvedChatClientName`, `ResolvedModelId`) and emits a `ModelRequestStarted` event, `Automatic provider: OpenRouter · model` (`Data.reason = automatic_provider`, with the modules considered). Resumes, continuations and delegated children reuse the recorded choice. When no module is usable the run fails with `RunFailed` and `reason: provider_not_configured`. A host without a module registry registers no resolver and the agent keeps the provider its definition names. See [Provider configuration reference](../providers/configuration-reference.md#default-agent-provider).

## Run model

### `AgentRunRequest`

```csharp
public sealed record AgentRunRequest(AgentId AgentId, string Input)
{
    public AgentRunExecutionMode ExecutionMode { get; init; } = AgentRunExecutionMode.Auto;
    public Guid? RunId { get; init; }
    public string? SessionId { get; init; }
    public required string TenantId { get; init; }
    public string UserId { get; init; } = string.Empty;
    public IReadOnlyList<string> AttachmentFileIds { get; init; } = [];
    public AgentRunId? RootRunId { get; init; }
    public AgentRunId? ParentRunId { get; init; }
    public int DelegationDepth { get; init; }
    public IReadOnlyList<AgentId> DelegationChain { get; init; } = Array.Empty<AgentId>();
    public string? ParentChatClientName { get; init; }
    public string? ParentModelId { get; init; }
    public string? ChatClientNameOverride { get; init; }
    public string? ModelIdOverride { get; init; }
    public IReadOnlyList<MediaReference> MediaReferences { get; init; } = [];
    public bool AllowsUserQuestions { get; init; }
    public float? TemperatureOverride { get; init; }
}
```

`ExecutionMode` chooses the loop. `Auto` uses the model when a chat client
resolves and otherwise enters the deterministic path without parsing the input
as a plan. `Model` always uses the model and fails the run
(`model_execution_unavailable`) when no client resolves. `Deterministic`
follows a `tool-seq:` or `tool-parallel:` plan in the input and is the only mode
that reads one, so only a trusted caller should set it. The explicit
`ChatClientNameOverride`/`ModelIdOverride` pair selects a tenant-aware client
for a top-level request; `ParentChatClientName`/`ParentModelId` are inherited
by delegated children when their own agent does not specify a route.

`RootRunId`/`ParentRunId`/`DelegationChain` are populated by [multi-agent
delegation](../runtime/execution-loop.md#multi-agent-delegation) — never set
these directly for a top-level run.

### `AgentRun`

Represents the state of a specific execution.

```csharp
public sealed record AgentRun(
    AgentRunId Id,
    AgentId AgentId,
    AgentVersionId VersionId,
    AgentRunState State,
    string Input,
    string TenantId,
    DateTimeOffset CreatedAt)
{
    public string? SessionId { get; init; }
    public string UserId { get; init; } = string.Empty;
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public string? ErrorMessage { get; init; }
    public AgentRunExecutionMode ExecutionMode { get; init; } = AgentRunExecutionMode.Auto;
    public string? ResolvedChatClientName { get; init; }
    public string? ResolvedModelId { get; init; }
    public ToolCallCheckpoint? ToolCallCheckpoint { get; init; }
    public IReadOnlyList<string> AttachmentFileIds { get; init; } = [];
    public IReadOnlyList<MediaReference> MediaReferences { get; init; } = [];
    public bool AllowsUserQuestions { get; init; }

    // Delegation link, written when a delegated child run is created. Top-level runs keep the defaults.
    public AgentRunId? ParentRunId { get; init; }
    public AgentRunId? RootRunId { get; init; }
    public int DelegationDepth { get; init; }
    public IReadOnlyList<AgentId> DelegationChain { get; init; } = [];
    public string? ParentChatClientName { get; init; }
    public string? ParentModelId { get; init; }
    public DateTimeOffset? LastHeartbeatAt { get; init; }
    public long FencingToken { get; init; }
}
```

The delegation fields mirror the members of `AgentRunRequest` with the same names. They make the link between a child
and its parent durable, so a parent paused on a delegated child can be resumed after a restart or on another node. All of
them are optional for records written before they existed. The resolved execution route and
`ToolCallCheckpoint` also support continuation, while `LastHeartbeatAt` is maintained by lease-based orchestration.
`FencingToken` is the highest lease epoch a worker has recorded for the run (0 when none did, and for every run stored
before it existed); the store refuses a write from a worker with a lower one, see
[run fencing](../runtime/execution-loop.md#run-fencing).

### `RunStep`

`IRunStore` can append these caller-supplied step records, but the current Runtime does not call
`AppendStepAsync`. Run history is represented by `AgentRunEvent`; completed tool calls are deduplicated through
`IRunStepIdempotencyStore`.

```csharp
public sealed record RunStep(
    Guid Id, int Sequence, string StepType,
    string Payload, DateTimeOffset Timestamp);
```

### `RunCompletion`

```csharp
public sealed record RunCompletion
{
    public RunCompletion(
        AgentRunId RunId,
        AgentRunState FinalState,
        DateTimeOffset CompletedAt,
        string? ErrorMessage = null)
    {
        if (!AgentRunTransitions.IsTerminal(FinalState))
            throw new ArgumentOutOfRangeException(nameof(FinalState));
        this.RunId = RunId;
        this.FinalState = FinalState;
        this.CompletedAt = CompletedAt;
        this.ErrorMessage = ErrorMessage;
    }

    public AgentRunId RunId { get; init; }
    public AgentRunState FinalState { get; init; }
    public DateTimeOffset CompletedAt { get; init; }
    public string? ErrorMessage { get; init; }
}
```

The actual record constructor rejects a nonterminal `FinalState` with `ArgumentOutOfRangeException`.

### `AgentRunCheckpoint`

Durable snapshot of a run's processing state, persisted after each event for
distributed recovery — see [distributed orchestration and
recovery](../runtime/execution-loop.md#distributed-orchestration-and-recovery).

```csharp
public sealed record AgentRunCheckpoint(
    AgentRunId RunId,
    AgentRunState State,
    long LastSequence,
    DateTimeOffset UpdatedAt)
{
    public AgentRunEventType? LastEventType { get; init; }
    public string? LastMessage { get; init; }
    public long FencingToken { get; init; }
}
```

`FencingToken` is the lease epoch of the worker that wrote the checkpoint (on a stored checkpoint, the highest the store
accepted); see [run fencing](../runtime/execution-loop.md#run-fencing).

### `ToolCallCheckpoint`

The durable in-flight model tool round is stored on `AgentRun`, separately from
the per-event `AgentRunCheckpoint`. It contains the full call list, results
already produced, the pending approval decision, and the run-wide tool,
delegation and iteration counters. A waiting run can therefore resume without
repeating completed calls when the transcript is still available. The
checkpoint does not itself contain the full conversation transcript.

```csharp
public sealed record ToolCallCheckpoint(
    IReadOnlyList<ToolCallCheckpointEntry> Calls,
    IReadOnlyList<ToolCallCheckpointResult> CompletedCalls,
    string? WaitingForApprovalCallId = null,
    bool? ApprovalGranted = null,
    string? ApprovalReason = null,
    DateTimeOffset? CreatedAt = null,
    string? ApprovalDecidedBy = null,
    int? ToolCallCount = null,
    int? DelegationCount = null,
    int? IterationCount = null,
    ToolCallDelegationWait? WaitingForDelegation = null,
    Guid? CliApprovalId = null,
    int? CliPauseCount = null);
```

A CLI run has no model round to replay. When an attempt pauses, its checkpoint has one `Calls` entry (the pending
approval or delegation call, `ArgumentsJson` `{}`), `CliApprovalId` (the pending `CliApprovalRecord`; null for a wait on
a delegated child, which uses `WaitingForDelegation`) and `CliPauseCount` (pauses used so far, compared with
`Runtime:CliAgents:MaxApprovalPausesPerRun`). A non-null `CliPauseCount` marks the checkpoint as a CLI one: the resume
starts a new attempt on the same run instead of replaying a round. `CliApprovalRecord` carries the nullable `RunId` of the
run that asked, so a decision can find the waiting run. See [CLI agents](../runtime/cli-agents.md#durable-approvals).

For approval resumption after a process restart, the run/checkpoint/event
stores must be shared and the session transcript must be available from
`IChatSessionStore`/`IChatMessageStore`. Without a saved transcript or chat
history, the runtime refuses the decision/resume and leaves the run waiting.

### `RunStepIdempotencyRecord`

Tracks tool-call deduplication within a run. Keyed by `(RunId, StepType, StepKey)`.

```csharp
public sealed record RunStepIdempotencyRecord(
    AgentRunId RunId, string StepType, string StepKey, DateTimeOffset CreatedAt)
{
    public bool Completed { get; init; }
    public bool IsError { get; init; }
    public string Response { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}
```

### `DelegationOutcome`

Typed result returned to the parent agent after a child run completes via delegation.

```csharp
public sealed record DelegationOutcome(
    AgentId TargetAgentId,
    AgentRunId ChildRunId,
    AgentRunState Status,
    string Answer)
{
    public bool IsError => Status is not AgentRunState.Completed;
}
```

## Enums

### `AgentRunState`

```csharp
public enum AgentRunState
{
    Created,
    Queued,
    Running,
    WaitingForApproval,
    Completed,
    Failed,
    Cancelled,
    TimedOut,
    WaitingForInput,
    Capped          // A limit stopped the run, or it used up its task budget
}
```

The legal transitions are defined once, in `AgentRunTransitions`, and every run store enforces them. A terminal state
(`Completed`, `Failed`, `Cancelled`, `TimedOut`, `Capped`) never changes again.

| From | To |
| --- | --- |
| `Created` | `Queued`, `Failed`, `Cancelled` |
| `Queued` | `Running`, `Failed`, `Cancelled` |
| `Running` | `WaitingForApproval`, `WaitingForInput`, `Completed`, `Failed`, `Cancelled`, `TimedOut`, `Capped` |
| `WaitingForApproval` | `Running`, `WaitingForInput`, `Failed`, `Cancelled`, `TimedOut` |
| `WaitingForInput` | `Running`, `WaitingForApproval`, `Failed`, `Cancelled`, `TimedOut` |

`WaitingForInput` is a run that asked its user a question ([Asking the user during a run](../runtime/user-questions.md)). A run
that waits on a delegated child moves between the two waiting states as the child does.

A run that never started cannot be `Completed` or `TimedOut`: it has no result and no clock.

### `ToolRisk`

Controls approval gates and authorization checks — see [tool authorization](tools-hooks-placeholders.md#toolrisk-and-approval).

```csharp
public enum ToolRisk
{
    ReadOnly,     // No approval needed
    Write,        // Side effects but non-destructive
    Destructive,  // Requires approval by default
    Privileged    // Requires elevated permissions
}
```

### `LariErrorCategory`

Stable error categories for all runtime failures. Provider-specific error data appears in diagnostics but not in the public contract.

```csharp
public enum LariErrorCategory
{
    InvalidRequest,
    Unauthorized,
    PolicyDenied,
    ModelUnavailable,
    RateLimited,
    ContextLimitExceeded,
    ToolFailed,
    ToolTimedOut,
    McpUnavailable,
    RetrievalFailed,
    PersistenceFailed,
    BudgetExceeded,
    Cancelled,
    ProviderError,
    InternalError,
    ProviderQuotaExceeded, // Provider account quota or billing exhausted; never retryable
    ContentFiltered        // The provider's content policy removed or refused the result; never retryable
}
```

`ContentFiltered` is the provider's own content policy refusing or removing a result (Veo and Imagen filtering a generated video or image); `PolicyDenied` stays the framework's own policy engine. `ContentFiltered` is not retryable, never switches to a fallback model, and counts as a `provider_error` failure reason. It was reported as `PolicyDenied` before; a client that matched that category for filtered media must match `ContentFiltered`.

## Run events

### `AgentRunEvent`

```csharp
public sealed record AgentRunEvent(
    AgentRunEventType Type,
    string Message,
    DateTimeOffset Timestamp)
{
    public Guid EventId { get; init; } = Guid.CreateVersion7();
    public int SchemaVersion { get; init; } = 1;
    public AgentRunId RunId { get; init; } = new AgentRunId(Guid.Empty);
    public AgentRunId? RootRunId { get; init; }
    public AgentRunId? ParentRunId { get; init; }
    public AgentRunId? SourceRunId { get; init; }
    public string? AgentName { get; init; }
    public string TenantId { get; init; } = string.Empty;
    public string? SessionId { get; init; }
    public long Sequence { get; init; }
    public object? Data { get; init; }
    public string? FinishReason { get; init; }
    public AgentRunError? Error { get; init; }
}

public sealed record AgentRunError(string Kind, bool Retryable);
```

`EventId` defaults to a GUID v7 and `SchemaVersion` defaults to 1. `SourceRunId`
marks an event projected from a delegated child onto the root stream;
`SessionId` lets the persistent event archive query a full session trace.
`Data` is event-specific and may be null.

`FinishReason` says why the model stopped: `stop`, `length` (the answer was cut at an output or context limit), `tool_calls`,
`content_filter` or a value of the provider. It is set on `UsageRecorded` (one per model call) and on the `RunCompleted` or `RunFailed`
event of a run that ends on the answer of a model call. For an external CLI agent only `length` is set, when Claude Code reports a
`max_tokens` or context-window stop or OpenCode a `length` step; Codex reports no stop reason. A run whose model reaches the limit
before producing any text or tool call fails with the reason `output_limit_reached`, which is not retryable unchanged.

`Error` is the structured cause of a `RunFailed` event. `Kind` is the `LariErrorCategory` name when the failure has one (`RateLimited`,
`ProviderQuotaExceeded`, ...), otherwise the stable `reason` code of the event data (`timed_out`, `iteration_limit`,
`empty_model_response`, ...), `abandoned` for a run recovered from a dead node, or `InternalError`. `Retryable` says whether the same
request may succeed if run again; it does not say that doing so is free of repeated tool side effects. Both fields are left out of the
JSON when null, so events stored before they existed read unchanged.

### `AgentRunEventType`

All 46 event types:

| Event | Description |
| --- | --- |
| `RunCreated` | Run record persisted, before execution begins |
| `RunStarted` | Runtime begins processing the run. Its data carries the message the run answers: `input` (clipped to 4,000 characters), `inputCharacters` and `inputTruncated`, so the run trace shows what was asked. Events written before this field existed have no data |
| `AgentStarted` | Agent definition resolved |
| `ContextAssemblyStarted` | Chat history and system prompt being assembled |
| `RetrievalCompleted` | RAG retrieval finished |
| `ModelRequestStarted` | Model call initiated |
| `OutputDeltaProduced` | Streaming token delta from the model |
| `ReasoningDeltaProduced` | Plain reasoning delta, when the provider exposes it; protected provider reasoning data is not published |
| `ToolCallRequested` | Model requested a tool invocation. `Data` carries `tools` (`callId` and `name` of each call of the round), `brandId` and `channelId` of the run, so a trace shows which tools were asked for and under which brand |
| `ApprovalRequested` | Tool requires human approval before execution |
| `ToolCallStarted` | Tool invocation began |
| `ToolCallProgressed` | Tool reported intermediate progress |
| `ToolCallCompleted` | Tool invocation finished |

Tool events (`ToolCallStarted`, `ToolCallCompleted`, `ApprovalRequested`, `ToolAuthorizationDenied`) carry `annotation`, the tool's activity label **as a template** (`Searching the knowledge base for ${query}`), and `annotationText`, the label the runtime rendered from the call's arguments (single line, control characters removed, at most 200 characters). `annotationText` is `null` when a placeholder has no usable value, for example a call that failed argument validation: showing "Searching the knowledge base for" would be misleading, so a client falls back to the tool name. The web chat uses `annotationText` when present and otherwise renders the template from the call's arguments itself.
| `DelegationStarted` | Agent delegated to a child agent |
| `DelegationCompleted` | Child agent returned a result; `cutOff` is true when its answer was cut at its output limit, and the result handed to the parent says so |
| `UsageRecorded` | Token usage and cost calculated, one per model call. Its data carries `tokens`, `estimatedCost`, `currency`, `cacheReadWeight` (the weight of a cache-read token against a token budget; absent when the call read nothing from the cache) and `budgetTokens` (what the call counts against a token budget). The run trace screen adds these up in its usage panel |
| `ArtifactProduced` | Non-text artifact generated |
| `RunCompleted` | Run finished successfully. Its data carries the final response, the text of the last model answer (the one that asked for no tool; for a CLI agent the whole attempt output, and for a run resumed after an approval the answer of the resumed run): `output` (clipped to 4,000 characters, like the `RunStarted` input), `outputCharacters` (the full length) and `outputTruncated` (true when the event clipped the text, or when the model stopped at its output or context limit, `finishReason` `length`; the chat then says the answer is incomplete), so the run trace shows the answer. A delegated child ends with its own `RunCompleted` and response on its own run. The data is absent when the run produced no text (for example with `MaxIterations` of 0), and a failed, cancelled or budget-stopped run carries no `output`. The chat keeps the whole answer; the events API and the stream carry only the clipped copy. Events written before this field existed have no data (the trace then assembles the text from the output events) |
| `RunFailed` | Run terminated with an error |
| `RunCancelled` | Run was cancelled |
| `ToolAuthorizationDenied` | Tool invocation rejected by authorization |
| `BudgetExceeded` | Budget limit reached |
| `BudgetAlert` | Usage crossed a configured warning threshold without ending the run |
| `ContextCompacted` | The runtime reduced the assembled context before another model call |
| `ContextLimitExceeded` | The provider still rejected the context after compaction retries; the run fails |
| `SkillActivated` | A `read_skill` call granted the skill's allowed tools for the remainder of the run and of the conversation (a refused read publishes none) |
| `SkillRestored` | A run of a chat session started with skills that earlier turns had read, or dropped some of them (`restored` and `dropped` with a reason); published once before the first model call, only when there is something to report |
| `SkillSearchPerformed` | A `search_skills` call recorded the query and matched keys |
| `DomainStageCompleted` | A module reported completion of a durable workflow stage |
| `CitationsRecorded` | The runtime recorded the knowledge base documents a search returned to the model or to an external CLI attempt. What the answer cited of them is in [`RunCompleted`](../rag/index.md#downloading-source-documents) |
| `AttachmentsStaged` | Caller-authorized files copied into an external CLI attempt workspace |
| `OutcomeEvaluated` | The final answer was scored against the agent's rubric (`attempt`, `passed`, `score`, `criteria`, `stopped`), see [Outcomes](../runtime/outcomes.md) |
| `BackgroundActionRequested` | A background tool call was recorded as a durable action and its id went back to the model; the run did not wait |
| `BackgroundActionApproved` / `BackgroundActionRejected` / `BackgroundActionCancelled` | A person decided a background action |
| `BackgroundActionStarted` / `BackgroundActionSucceeded` / `BackgroundActionFailed` | The background executor started, finished or failed an action |
| `BackgroundActionExpired` | A pending background action expired without a decision |
| `BackgroundActionProgress` | The tool of a running background action reported progress (`actionId`, `toolName`, `percent`, `message`) |
| `UserQuestionAsked` | The run asked its user a question and waits in `WaitingForInput` (`toolCallId`, `questions`, `expiresAt`), see [Asking the user during a run](../runtime/user-questions.md) |
| `UserQuestionAnswered` | A pending question was answered, dismissed or expired (`toolCallId`, `status`; never the answer text) |
| `HookStarted` | A hook began running for an event of the run. `data`: `hookName`, `scope` (`global` or `agent`), `triggerEventType`, `actionType`, `target` (a tool name or a command id) |
| `HookCompleted` | A hook finished. `data` adds `durationMs` and `outcome` (`completed`) |
| `HookFailed` | A hook failed (including an `ExecuteTool` hook whose tool returned an error result; an unknown tool is not a failure) or did not finish in time; the run is unaffected. `data` adds `durationMs`, `outcome` (`failed`, or `cancelled` when the run was cancelled or the hook time limit passed) and `error`, a short redacted summary (at most 200 characters) |
| `ApprovalDecided` | A person approved or rejected a tool call the run was waiting on (hub, REST approval routes or a CLI approval). `data`: `toolCallId`, `decision` (`approved` or `rejected`), `decidedBy` and, for a rejection, `reason`. Numbered like any run event, so it reaches every replica and is replayed from the history; it replaces the former hub-only `OnStatusChanged` message |

The `Hook*` events report a hook's own execution, in order, after the event that triggered it: a `HookStarted` is always followed by a `HookCompleted` or a `HookFailed` of the same hook. They carry no command text, no tool arguments and no raw error output of a host command (only its first sentence, such as the exit code). They never trigger hooks themselves, so a hook cannot start itself, and an authored hook cannot be bound to them. Because they follow their trigger, hooks of the terminal event (`RunCompleted`) report after it: a client that stops at the terminal event does not see them live, but the stored history (`GET /api/lari/runs/{runId}/events`) has them. See [Hook run events](../runtime/hooks-and-placeholders.md#hook-run-events).

The `BackgroundAction*` events belong to the run that asked for the action but can be published after the run has ended; see [Background tools](../runtime/background-tools.md#events-and-audit).

Every event type here, except the later `BackgroundAction*` events (approved, rejected, cancelled, started, succeeded, failed and expired, which are published after the run's turn, outside any hook context) and the `Hook*` events (which report hooks and never trigger them), can trigger a [hook](tools-hooks-placeholders.md#hooks-and-automation) or be streamed to a client via the [run event stream](../api/index.md).

## Chat and session

### `ChatSession`

```csharp
public sealed record ChatSession(
    Guid Id, string TenantId, DateTimeOffset CreatedAt,
    string? UserId = null)
{
    public string? Title { get; init; }
    public AgentId? DefaultAgentId { get; init; }
    public Dictionary<string, string> Metadata { get; init; } = new();
    public TokenUsage TotalUsage { get; init; } = new(0, 0, 0, 0);
    public decimal TotalCost { get; init; }
    public string Currency { get; init; } = "USD";
    public Dictionary<string, ModelUsage> ModelUsage { get; init; } = new();
    public int EmbeddingTokens { get; init; } = 0;
    public decimal EmbeddingCost { get; init; } = 0;
}
```

### `ChatMessageRecord`

A persistent representation of a chat message (role, text, structured AI content and run metadata); it does not store token usage. `TenantId` records the owning tenant; history is read by session and tenant, so a message without a tenant (stored by an older version) is not returned. `Sequence` is assigned by the store when the message is added and increases strictly within a session; history is ordered by `CreatedAt` and then `Sequence`, so messages stored in the same instant (a tool call and its result) keep their insertion order. It is 0 on messages stored before the sequence existed, and a value supplied by the caller is ignored. MongoDB keeps the counter in the `chat_message_counters` collection (one document per session, removed with the session). Token usage and cost aggregates live on `ChatSession`, including the per-model breakdown and embedding totals.

## See also

- [Ports & Store Interfaces](ports-and-interfaces.md) — `IAgentRuntime`, `IAgentRegistry`, `IRunStore`, `IRunEventBus`, `IChatSessionStore`
- [Execution loop](../runtime/execution-loop.md) — how `InMemoryAgentRuntime` drives an `AgentRun` through these states
- [Multi-agent delegation](../runtime/execution-loop.md#multi-agent-delegation) — how `DelegationOutcome`/`DelegationChain` get populated
