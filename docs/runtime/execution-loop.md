← [Runtime](index.md) · [Documentation home](../README.md)

# Execution Loop

`InMemoryAgentRuntime` is the primary implementation of
[`IAgentRuntime`](../core/ports-and-interfaces.md#iagentruntime). It
orchestrates the agent loop, model calls, tool execution, and
[`AgentRunEvent`](../core/agents-and-runs.md#run-events) production.

## Execution loop

1. **Quota Validation**: Calls `IBudgetService.ValidateAccessAsync`. Execution fails early with `BudgetExceeded` if the budget is exceeded. Before each model call the runtime also checks the per-conversation token limit against the usage the session has already recorded, so a conversation that is over its limit makes no further provider call. A CLI attempt whose profile sets `CapFromBudget` also gets its cap from the remaining headroom before the process starts (see [CLI agents](cli-agents.md#budget-and-usage)).
2. **Context Assembly**: Gathers chat history from `IChatMessageStore` and assembles the system prompt. History is loaded by whole turns: the window starts on a user message, and a tool call that has no stored result gets a synthetic one (`ToolPairSanitizer`), so a provider never receives a half turn. [Placeholders](../placeholders/index.md) (`${{name}}`) are substituted in the system prompt and user input. The assembled message list is passed through [context compaction](#context-compaction) before every model call.
3. **Model Call**: Invokes the `IChatClient` resolved from `IChatClientProvider` using the agent's `ChatClientName`.
4. **Cost Calculation**: Uses `ICostCalculator` and `ModelPricing` from `IPricingService` to estimate the run's financial cost, including prompt cache hit/miss breakdown — see [Budgets, Memory & Identity](../core/budgets-memory-identity.md#budget-and-financial). The model that is priced and recorded is, in order, the model id the response reports, the agent's `ModelId`, and the chat client's default model.
5. **Event Streaming**: Streams `AgentRunEvent` instances including `OutputDeltaProduced` for token deltas, `ReasoningDeltaProduced` for the model's extended-thinking/reasoning deltas (when the resolved `IChatClient` maps them to `TextReasoningContent` — currently the Anthropic, Google Vertex AI, Amazon Bedrock, OpenRouter and Z.ai chat clients; there is no OpenAI chat client: the OpenAI package covers image generation and speech only), and `UsageRecorded` with cost data. The provider's opaque signed reasoning blob (`TextReasoningContent.ProtectedData`), when present, is preserved on the persisted assistant message for round-trip back to the provider on the next turn — required by providers that reject a later tool-use turn without it (e.g. Claude extended thinking) — but is never included in the published event or sent to the client.
6. **Hook Processing**: For every event published, `IHookService` checks for matching global or agent-specific hooks and executes them via `IHookExecutor` — see [Hooks & Placeholders](hooks-and-placeholders.md#hooks-and-automation).
7. **Tool Handling**: If the model requests a tool, the runtime validates required parameters, checks authorization via `ILariAuthorizationService`, checks approval gates (for `ToolRisk >= Destructive`), and invokes via `IToolInvoker`. A call whose id is blank, or repeats an id already used in the same round, gets an id of its own (`call-<iteration>-<index>`) before the round is stored, so every call runs once and gets its own result.
8. **Iteration**: Repeats the loop until a final response is generated or [limits](security-and-diagnostics.md#runtime-limits) are reached.
9. **Session Update**: Persists `TotalCost` and `TotalUsage` back to `ChatSession`.

Every tool call, in the model loop and in a deterministic plan, needs a resolved descriptor. A call whose descriptor does
not resolve (unregistered tool, or a module that is not enabled for the tenant) is denied with reason
`tool_descriptor_unavailable` and never reaches the invoker.

### Structured output

An agent can require its final answer to follow a JSON Schema. Set `AgentDefinition.ResponseSchema` (an `AgentResponseSchema` with a `Name`, the schema document as `SchemaJson` and a `Strict` flag, true by default). `null`, the default and the value of every record stored before the member existed, changes nothing: the request to the model is byte-identical to what it was.

With a schema, the runtime does three things:

1. **Asks the model for it.** Every model call of the run carries `ChatOptions.ResponseFormat = ChatResponseFormat.ForJsonSchema(schema, name)`, and the `Strict` flag travels as the chat option `lari.structured_output.strict`. Each provider client maps this to what its API supports; see [Structured output by provider](../providers/index.md#structured-output-by-provider). A client that cannot honor the format raises a non-retryable `InvalidRequest` error before anything is sent. Its message starts with `[structured_output_unsupported]` and names the provider, and `Exception.Data["lari.error_code"]` holds the same code, so the run fails instead of the schema being ignored.
2. **Checks the final answer.** When the model answers without requesting tools, its text is validated against the schema. The validator is the one the [CLI structured output](cli-agents.md#structured-output) uses (`JsonSchemaSubset`): `type`, `enum`, `const`, `properties`, `required`, `additionalProperties: false`, `items` and numeric, length and item-count limits. Other keywords are sent to the provider but are not enforced by the runtime, so the guarantee for them is whatever the provider gives. Text before the final answer (an assistant message that requested tools) is not validated.
3. **Fails closed.** A final answer that is not JSON, or does not satisfy the schema, ends the run as `Failed`. The `RunFailed` event carries `data.reason` and `data.code` set to `structured_output_invalid`, the `violation` (a path such as `$.label: not one of the allowed values.`, never the offending value) and `outputCharacters`. The model is not asked again: a silent retry would hide the failure and bill a second call. The answer has already been streamed and stored in the conversation, so the raw text stays in the transcript. It is also written to the log as the structured property `RawOutput` (cut at 4,000 characters), never into the event, so it passes through the log redaction of the host's logging pipeline like any other logged content. A schema that is not a JSON object, or whose name is invalid, fails the run before any model call with reason and code `response_schema_invalid`, a different code from a bad answer.

The schema applies to the native model loop. A CLI agent keeps using the `OutputSchema` of its profile; the admin API refuses a response schema on a CLI agent. Deterministic runs (no model) ignore it.

### Deterministic tool plans

A `tool-seq:` or `tool-parallel:` plan in the request input is read only when the caller sets
`AgentRunExecutionMode.Deterministic`; `Auto` and `Model` treat the input as ordinary text. The plan is read once, from
the request: the output of a tool is never parsed as a new plan. A step may only name a tool that the model loop would
offer to this agent in this run (the same eligible set, built from the agent's tools, its knowledge bases and the skills
it has read, after module enablement and exposure policy). Any other tool name gets the error result
`Tool '<name>' is not enabled for agent '<agent>' in this run.` and no invocation. A step that names one of the agent's delegation targets (`delegate_to_<name>`, or the older `agent_<Name>` alias) is a
delegation and is not checked against that set; see [Delegation from a deterministic plan](#delegation-from-a-deterministic-plan). Every step runs, including two steps that call the same tool: the
first occurrence uses the tool name as its tool-use id, the n-th uses `<name>#<n>`.

## Tool-call pipeline

Every tool call goes through one pipeline, `IToolCallPipeline` (`DefaultToolCallPipeline`), whatever asks for it: the model
loop, a deterministic plan, the CLI tool bridge, a hook or a `ToolResult` placeholder. The stages are:

1. **Resolve.** A name outside the caller's visible set (`VisibleToolNames`) is refused (`tool_not_visible`); otherwise the
   live registry decides, and the descriptor saved on the agent is used only for names no registry knows. No descriptor
   means no call (`tool_descriptor_unavailable`).
2. **Validate.** The arguments are checked before anything else costs a human decision: against the JSON Schema the model
   was given (`ToolDescriptor.InputSchemaJson`: `type`, `required`, `properties`, `items`, `enum` and a boolean
   `additionalProperties`, with the path of each problem, for example `filter.Max: expected integer but received string`;
   other keywords are ignored and a doubtful value is accepted), or against the flat parameters when a descriptor has no
   schema. Blank or `null` arguments count as an empty object. The result starts with `Schema validation failed: `.
3. **Authorize.** The same `ILariAuthorizationService.AuthorizeToolAsync` check for every origin.
4. **Approve.** A tool that needs approval needs a decision. The model loop pauses and asks; a plan, the CLI bridge, a hook
   and a placeholder cannot wait, so they refuse the call.
5. **Limit.** Per-tool `MaxConcurrency` and `MaxCallsPerMinute` (see [Per-tool limits](#per-tool-limits)).
6. **Invoke.** With the per-tool time limit (`MaxIndividualToolDuration`). A failure comes back as a result with the
   exception, it is not thrown.
7. **Bound.** The result is truncated, or saved to a file and replaced by a short message, like every tool result.
8. **Record.** The outcome is stored in the run-step store under the tool-use id, so a repeated call of the same step
   returns the recorded result and a concurrent duplicate is refused. A call that belongs to no run is not recorded.

### Per-tool limits

The limit stage refuses a call that would exceed the tool's `MaxConcurrency` or `MaxCallsPerMinute` for its tenant before the
step store is touched, so a retry of the same call can still run. The result is `Limited` with `rate_limited` and
`IsRetryable`. The limiter is in memory: with several nodes the effective limit is multiplied by the node count.

### Error codes

A result that is not a success carries `ToolInvocationResult.ErrorCode` and `IsRetryable`, and the `ToolCallCompleted` events
of the model loop and of plans carry them as the additive `errorCode` and `retryable` keys:

| Code | When | Retryable |
| --- | --- | --- |
| `tool_not_visible` | the name was not offered, or no descriptor is available | no |
| `invalid_arguments` | schema validation failed | no |
| `authorization_denied` | the authorization check refused | no |
| `approval_required` / `approval_rejected` | no decision yet, or a reviewer said no | no |
| `rate_limited` | the tool's `MaxConcurrency` or `MaxCallsPerMinute` was reached, or the same step is already in progress | yes |
| `timeout` | `MaxIndividualToolDuration` elapsed | yes |
| `tool_failed` | the invoker threw | no |
| `tool_error` | the tool answered with an error (an MCP `isError`, a failing HTTP status of an API tool) | HTTP 408, 429 and 5xx only |
| `tool_error` / `not_found` / `access_denied` / `invalid_arguments` | a built-in tool reported an expected failure on purpose by throwing `ToolExecutionException` (a missing file, a path outside the workspace, a bad range or URL, a failed fetch); the response is the tool's short message, with no stack trace | no |

The loop that asked still owns its own events, checkpoints and placeholder substitution of the result; the pipeline only
decides and runs.

## Approval flow

When a tool requires approval (`RequiresApproval == true` or `Risk >= ToolRisk.Destructive`):

1. The run enters `WaitingForApproval` state.
2. An `ApprovalRequested` event is published with the tool call details. Its `data` carries `toolCallId`, `toolName`,
   `arguments` (exactly what will be invoked after approval, as sent by the model), `risk`, `requiresApproval` and the
   tool's `description`. When the request is repeated for a run that is still waiting, the event is rebuilt from the
   saved checkpoint and carries `toolCallId`, `toolName` and `arguments` only.
3. An authorized user calls `ApproveToolAsync` or `RejectToolAsync`.
4. The runtime resumes execution, restoring pending tool calls from durable history.
   After a process restart, that requires the durable run, tool-call checkpoint and event stores to be shared.
   A run with a chat session rebuilds the model request from the session's message history. A run without one (a
   delegated child, or a top-level run started without a session) keeps its model transcript in its own checkpoint
   (`ToolCallCheckpoint.TranscriptJson`, serialized with the `Microsoft.Extensions.AI` JSON options, protected reasoning data
   included), so any instance over the same run store can resume it; the stored copy is dropped when the run resumes, ends or
   is cancelled, is bounded by `RuntimeLimits.MaxPausedTranscriptBytes` (a larger transcript ends the run `Failed` with
   "The run's transcript is too large to pause." instead of pausing it), and is never logged or returned by the run API.
   A run paused by an earlier build has neither a session nor a stored transcript: the runtime refuses the decision and the
   resume and leaves the run waiting for approval.
   The web hosts offer the same decision from three places with one effect: the chat, the run trace and the Approvals screen
   (`/approvals`, fed by the read-only [approvals inbox API](../api/index.md#approvals-inbox-apilariapprovals)) all call
   `POST /api/lari/runs/{runId}/approvals/{toolCallId}/approve|reject`, which records the decision, audits the deciding user
   and starts the resume in the background, so the answer reaches the chat session even when no tab is open.
   **Background tools do not take this path.** A tool declared `ExecutionMode = Background` never pauses the run: the call is
   recorded as a durable background action, the model gets `{"actionId", "status"}` back in the same turn and the run goes on
   and completes. A tool that needs approval waits in the action (`PendingApproval`), decided in the Approvals screen; approving
   it does not resume anything, a hosted executor runs it and the model reads the result in a later turn with
   `get_background_action`. See [Background tools](background-tools.md). Inline tools behave as described here.
   **Background tools do not take this path.** A tool declared `ExecutionMode = Background` never pauses the run: the call is
   recorded as a durable background action, the model gets `{"actionId", "status"}` back in the same turn and the run goes on
   and completes. A tool that needs approval waits in the action (`PendingApproval`), decided in the Approvals screen; approving
   it does not resume anything, a hosted executor runs it and the model reads the result in a later turn with
   `get_background_action`. See [Background tools](background-tools.md). Inline tools behave as described here.
5. Approval decisions are keyed by `(RunId, CallId)` and consumed on use (not replayable).
   A resume that fails (the model stream throws, a store fails) ends the run `Failed` with one `RunFailed` event, a cancelled
   resume ends it `Cancelled`, and a resume that exceeds the time limit ends it `TimedOut`. A resume that is refused before it
   starts (the run has no resumable transcript, or its agent no longer exists) throws and leaves the run waiting.
   Resume and cancel are exclusive: each claims the run with a compare-and-set from `WaitingForApproval` to `Running`
   before it does anything else, and the caller that loses gets an `InvalidOperationException` (the web endpoints
   answer `409 Conflict`), so an approval and a cancel that arrive together end the run exactly once.
   A run that ends inside a tool round (cancelled while waiting, tool-call limit, a failure, a timeout) records a tool message
   with a result for every call of that round in the session, the real result for a call that ran and
   `ToolPairSanitizer.InterruptedResult` for one that did not, so the session never keeps an unanswered tool call.
   **CLI agents.** An external CLI cannot be suspended, so its pause ends the attempt. A typed workspace operation that
   needs approval (`workspace_write_file`, `workspace_run_command`) saves a CLI checkpoint (`CliApprovalId`,
   `CliPauseCount`), moves the run to `WaitingForApproval` and publishes one `ApprovalRequested` event whose `toolCallId`
   is the approval id and whose data holds a `summary`, never the arguments. `ApproveToolAsync` and `RejectToolAsync`
   decide the approval record and then the checkpoint, so the run endpoints, the hub and the CLI approval endpoints behave
   alike; `ResumeAsync` claims the run and runs a new attempt through the CLI path with a prompt that states the decision.
   The attempt may pause again, up to `MaxApprovalPausesPerRun`; an approval that expired ends the run `Failed`, and
   cancelling a waiting run revokes the approval. A delegated child that needs approval pauses the parent CLI run through the
   same `WaitingForDelegation` wait as a model run (the parent needs a chat session). Details: [CLI agents](cli-agents.md#durable-approvals).
6. The requester-versus-approver rule for privileged calls (the user who started the run cannot approve its privileged
   calls) uses the live descriptor, resolved as the loop resolves it: registry first, then the agent's saved descriptor
   only for names no registry knows. A privileged tool that comes from the registry or from a skill is therefore
   recognised even when the agent does not list it.
7. The web endpoints additionally require the `lari.tools.privileged` permission (the `administrator` profile has it) to
   approve a privileged call; see [Permission Model](../security/index.md#permission-model).

## Timeout enforcement

Each run has its own timeout source bounded by `RuntimeLimits.MaxExecutionDuration`, linked to the caller's token,
so a timeout is told apart from a cancellation by the caller. Each tool invocation is separately
bounded by `MaxIndividualToolDuration`, or by the tool's own `ToolDescriptor.Timeout` when it has one and it is shorter (the descriptor can never raise the runtime limit; with `MaxIndividualToolDuration` of zero the descriptor timeout applies alone, and with neither there is no limit). When the run-level timeout fires, the run ends in state `TimedOut` and
publishes one `RunFailed` event whose `data` carries `reason = "timed_out"`; there is no separate timeout event type.
A delegated child receives its parent's token, so a parent timeout ends the child `Cancelled` and the parent `TimedOut`.
See [Runtime Limits](security-and-diagnostics.md#runtime-limits) for every default.

## Stable request prefix across rounds

A provider that signs reasoning (Anthropic) binds each signed thinking block to the exact prefix it was produced for: the system text, the tools and every earlier message. Within a run, and from one turn of a session to the next, the request therefore only grows at the end:

- **System text.** Built once per run (agent prompt, placeholders, knowledge-base line, delegation protocol). Placeholders such as `{{date}}` and `{{time}}` are resolved once per run, so they do not change between rounds; they do change between two turns, which changes the system text of the later turn.
- **Tools.** Resolved before the first round. After a tool round that read a skill, the list is rebuilt with `AppendOnlyTools`: tools already offered keep their position and definition, the skill's tools are appended at the end (after the delegation functions), and a tool that is no longer offered is dropped. A later run of the same chat session builds its first list with the active skills' tools last, in the order of first activation, so it equals the list the earlier turn ended with ([Skills stay active for the whole conversation](../skills/conversation-activation.md)). Before this rule, a skill's tools were inserted before the background query tools and the delegation functions, which moved them.
- **Recalled memory.** The `<DURABLE_MEMORY_CONTEXT>` block is built once per new turn, added to the in-run messages before the user message and stored with the turn as a user-role record whose `Metadata["lari.message_kind"]` is `recalled_memory` (`ChatMessageKinds`). The next round and every later turn load it from the history and resend the same text. Earlier, the block was only in memory, so the history of the next turn lacked it and the signed blocks of the earlier turn no longer matched. The conversation history endpoint (`GET /api/lari/sessions/{id}/history`) and the external CLI bridge skip these records; histories written before this change simply have no such record. The record also keeps the ids of the memories it was built from (`Metadata["lari.memory_ids"]`, a JSON array): when the history is loaded, a block whose memory was deleted (the user deleted it, an erasure or the retention sweep; the memory audit entry is marked deleted) is dropped and not resent, through `IMemoryContextInjector.AreStillRecallableAsync`. A memory the audit store does not know keeps its block.
- **Compaction.** Under the budget nothing is rewritten. A compaction pass rewrites the history, which is an expected, explicit break of the prefix, and it is kept to the smallest possible one: the summary is a user message (tagged `Metadata`/`AdditionalProperties["lari.message_kind"] = "compaction_summary"`, never persisted), so the `system` text is identical before and after a pass; a pass that fires compacts to `CompactionTargetRatio` (0.60), not to the trigger (0.85), so the next rounds append without compacting again; and the runtime clears the signed thinking payload (`ThinkingReplay.Reset`) of every message it keeps after each pass, proactive or reactive, and after a compaction of the loaded history. The client therefore sends no stale block in that request or in any later one; the blocks the model produces after the pass are signed for the new prefix and replay normally. Compaction is recomputed from the stored history at the start of each turn, so a long conversation pays one cache miss per turn after it first compacts. See [Context compaction](#context-compaction).

The test `PrefixStabilityCompactionTests` drives the runtime through a tool loop with large results and a model that signs every turn: the `system` text is the same in every round, no signed block from before the compaction is sent in that round or the next ones, and the rounds after it are append-only. The test `PrefixStabilityTests` (`Lari.AI.Runtime.Tests`) drives the runtime through three rounds with memory on and a skill read in round 1 (with and without delegation targets) and asserts that round n+1 equals round n plus the new messages, with the earlier tools first in the same order; a second test covers the next turn of a session. The Anthropic side is covered by `AnthropicPrefixStabilityTests`. If a prefix still differs, the Anthropic client repeats the request once without the thinking blocks, flags the response with `lari.anthropic.thinking_blocks_dropped` and increments the counter of the same name (label `reason="binding_mismatch"`); zero is the expected value on the normal path. Whether Anthropic accepts an assistant tool-use turn without its thinking block while thinking is enabled, and the cache hit ratio before and after, are measured live.

## Context compaction

Before every model call, the assembled message list is passed through an
`IContextCompactor`, resolved per call from `RuntimeContextOptions` /
`RuntimeContextBudget` (character-ratio token estimate by default; a
provider-specific `ITokenCounter` can be registered for a more accurate
count). Two strategies exist, selected via `RuntimeContextBudget.Strategy`
(global default in `RuntimeContextOptions.Strategy`, overridable per
provider/model in `ModelProfiles`); both can be set from `Runtime:Context:Strategy`,
`Runtime:Context:SummarizationChatClientName`, `Runtime:Context:CompactionTriggerRatio` and `Runtime:Context:CompactionTargetRatio`, see
[Context window options](security-and-diagnostics.md#context-window-options):

- **`Extractive`** (default): `ExtractiveContextCompactor`, a deterministic,
  no-model-call truncation. It preserves the system prompt and the newest
  messages, dropping the oldest ones and replacing them with a bounded,
  truncated excerpt list. Zero extra cost or latency.
- **`Summarized`**: `SummarizingContextCompactor`. For the messages the
  extractive strategy would otherwise drop, it asks a configured chat
  client (`RuntimeContextBudget.SummarizationChatClientName`, resolved via
  `IChatClientProvider`) for a real summary, bounded by a 10-second timeout
  distinct from the run's cancellation. Falls back to the extractive
  strategy if no client is configured, resolution fails, the call times
  out, throws, or returns an empty response — compaction never fails a run.

Whichever strategy runs, a tool round (an assistant message with tool calls and the messages that answer them) is
never split. When the newest round, with the user message that started it, is still larger than the budget, it is
truncated, not dropped: every tool result keeps its call id and a shortened text, and every tool call is kept, so the model
never receives only the system messages. A message that is shortened keeps its shape: text and tool results are
truncated in proportion to their length, and tool calls are copied as they are.

A run keeps one compaction summary. It is a user message placed right after the system messages and tagged with
`lari.message_kind` = `compaction_summary` (its text starts with `Earlier context was compacted.`); it is never a system
message, because it is derived from untrusted history and because the system text is part of the cached request prefix.
On each pass the previous summary is treated as the oldest dropped content and is folded into the new summary (its header
removed, so headers do not nest). When the result still exceeds the budget it is trimmed in this order: the oldest kept
message, then the summary, then the system prompt.

The recalled-memory block (text starting with `<DURABLE_MEMORY_CONTEXT>`) is trimmed whatever its role. When it does not
fit it is removed whole (a cut block would lose its closing tags), it is never summarized (recalled memory is untrusted
data), and it never counts as the conversation's only message.

**Proactive trigger**: compaction runs before the assembled list even
reaches `RuntimeContextBudget.InputTokenBudget`, once it crosses
`CompactionTriggerRatio` (default 0.85) of that budget. This leaves
headroom for overhead the token counter can't see (tool schemas, provider
formatting) and gives a summarizing compactor room to work with instead of
being forced into last-message-only truncation at the hard cap. A pass that fires shrinks the list to
`CompactionTargetRatio` (default 0.60, always below the trigger), not to the trigger: after it, about a quarter of the
budget of new messages can be appended before the next pass, so the request prefix changes once instead of on every
round. The reactive pass (after a provider context-length error) keeps its 0.70 target. Each pass increments the counter
`lari.context.compactions` (labels `kind` = `proactive` or `reactive`, `strategy` = `extractive` or `summarized`). Each time
compaction actually shrinks the list, a `ContextCompacted` event is emitted
with a `ContextCompactionRecorded` payload (`TokensBefore`, `TokensAfter`,
`Strategy`, `Reactive`).

**Reactive retry**: if a provider still rejects the assembled prompt for
exceeding its context window — the token estimate is inherently
approximate — `IContextLengthExceededDetector` (a substring-matching
default; provider packages may register one that inspects the actual
status code/error body) recognizes the failure, and the runtime retries
with a tighter compaction target, up to
`RuntimeLimits.MaxContextCompactionRetries` (default 2) times. A retry is
only attempted if nothing from that model-call attempt has been streamed
to the caller yet, so a partial response is never silently replayed. Once
retries are exhausted, the run emits `ContextLimitExceeded` and completes
as `AgentRunState.Failed` instead of the provider exception propagating
unhandled.

## Distributed orchestration and recovery

`DistributedAgentRunOrchestrator` is an explicit host choice; configuring
MongoDB and Redis does not select it automatically. Call
`AddLariDistributedRunOrchestration()` and register a durable `IRunStore` plus
a shared `IDistributedLockService` (normally Redis). For multi-node behavior,
also register shared checkpoint, cancellation, event and step-idempotency
stores where the workflow needs them: the orchestrator otherwise falls back to
a no-op checkpoint store and process-local cancellation storage. The extension
also registers `AbandonedRunRecoveryService` and the continuation dispatcher.

Key behaviors:

- Exclusive per-run lease acquisition through `IDistributedLockService` (`RedisDistributedLockService`); the lease is 5 minutes and is renewed every 2.5 minutes by default.
- Lease renewal while a run is actively processing; processing stops if ownership is lost. The losing node writes no state
  and no terminal event for the run (`RunOwnership`, a process-local registry keyed by run id that the orchestrator marks
  before it cancels processing), because another node may own and be running it by then. A tool that was already running
  on the losing node still finishes; the step store makes its repeat on the new owner safe.
- Safe release semantics with owner-token verification.
- Fencing of a replaced worker: every lease acquisition draws a growing fencing token, and the stores refuse the writes of a worker whose token is lower than one they have seen (see [Run fencing](#run-fencing)).
- Sequence-safe resume via `IRunEventBus.GetLastSequenceAsync(...)`.
- Checkpoint persistence via `IRunCheckpointStore` after each event (`State`, `LastSequence`, `UpdatedAt`, `LastEventType`). When a dispatch takes a run it first writes the run's current state with the stored `LastSequence` and last event kept (0 only when no checkpoint exists), so a duplicate dispatch of a finished run, or a resume after an approval, never moves the last sequence back.
- Cross-node cancellation via `IRunCancellationStore` polled by `RunCancellationWatcher` (every 2 seconds).
- `AbandonedRunRecoveryService` sweeps every 30 seconds by default and marks stale `Running` runs as failed when their lease expires without renewal. It does not resume an arbitrary step; a new user request is needed to retry. It also fails runs that
  stayed `Queued` or `Created` because their worker died before the run started; a run without a heartbeat counts as stale when it
  was created before the cut-off, so a run accepted but not yet picked up by a worker for longer than the stale interval is failed.
- A parent that waited for a delegated child continues as its own dispatch. Both orchestrator registrations add
  `OrchestratorRunContinuationDispatcher` (`IRunContinuationDispatcher`); when the child finishes, the runtime stores the
  child's result in the parent's checkpoint and the dispatcher processes the parent through the orchestrator in the
  background, so the parent runs under its own lease, heartbeat and cancellation token and its events go to its own stream,
  not into the child's. A host that registers no dispatcher keeps the inline continuation inside the child's call.

### Run fencing

The lease alone cannot stop a worker that was frozen for longer than the lease (a long pause, a partition) and then wakes up believing it still owns the run: its renewal has not failed yet, so it goes on writing. Fencing closes that gap by making the stores refuse it.

- **The token.** `IDistributedLockHandle.FencingToken` is a number that grows with every acquisition of the same lease (`RedisDistributedLockService` draws it with an `INCR` in the Lua script that creates the lease; `InMemoryDistributedLockService` counts per resource). It does not change while the handle is renewed. `0` means the lock service issues no tokens: nothing is fenced and every write behaves as before fencing existed (`NoOpDistributedLockService` is such a service).
- **What carries it.** The orchestrator records its token when it takes a run, before anything else is read or written: in the run store with the first heartbeat (`IRunStore.TryRecordHeartbeatAsync`, which every renewal repeats), in the event bus (`IRunEventBus.TryFenceAsync`) and with the first checkpoint (`IRunCheckpointStore.TryUpsertAsync`). From then on the runtime sends it with every event it publishes for the run (`IRunEventBus.TryPublishAsync`), the orchestrator with every checkpoint, and the run's end carries it (`IRunStore.TryCompleteAsync`, after a fenced heartbeat that is checked before the run's tool round is touched).
- **The rule.** A store keeps the highest token it has accepted for the run (`RunFencing`). A write with a lower token is refused: nothing changes, the call returns `false`, and the check and the write are one atomic step (a Lua script in Redis, a conditional update or an update pipeline in MongoDB, a row lock or `ON CONFLICT ... WHERE` in PostgreSQL). The same token again is the same worker and is accepted. Token `0` is never refused and never lowers a stored token. The fence is judged first: a replaced worker is refused even for a run that already ended.
- **What the replaced worker does.** A refused write marks its `RunOwnership` lost, which cancels its processing loop. A refused publication makes the runtime throw `RunLeaseLostException` instead of publishing, and a refused checkpoint write makes the orchestrator throw it; `ProcessRunAsync` then ends with that exception (an `OperationCanceledException`), also when another exception was what stopped a worker that is marked lost. Two refusals end quietly instead: at claim time (the worker never takes the run, and the enumeration is empty) and in the run's end (the run is not ended, nothing is published, and the enumeration just finishes). In every case the worker leaves the run's cancellation flag and skill activations alone and releases only its own lease. `BackgroundRunDispatch` and `OrchestratorRunContinuationDispatcher` log `RunLeaseLostException` and do not fail the run, which belongs to the new holder (before fencing they failed it on any exception, including the cancellation of a worker that lost its lease). A refused heartbeat at a renewal stops the worker the same way, before it writes anything.
- **Takeover bumps the epoch.** Anyone who takes the lease gets the next token: a worker told to process the run again, or `AbandonedRunRecoveryService`, which fences the bus first, ends the run with its token and publishes `RunFailed` with it. A worker that takes a run reads the last event sequence only after its claim, so event sequences of a run strictly increase across a takeover. A duplicate dispatch of a run that already finished claims the run (the stored token rises), finds nothing to do, publishes nothing and leaves the checkpoint's last sequence and last event unchanged.

Limits:

- Only event publication, checkpoint writes, the heartbeat and the terminal transition are fenced. Other run store writes (the stored tool round, the move to `WaitingForApproval`) and the events of a delegated child run, which has no lease of its own, are not.
- The instant between a takeover and the new holder's first claim is not protected: a write the old worker makes there is accepted. It cannot reorder sequences (the new holder reads the last sequence after claiming), but the event is out of place.
- A tool the old worker had already started still finishes; the step store makes its repeat on the new holder safe.
- The registry of ownerships (`RunOwnershipRegistry`) is local to the process and keyed by run id. The orchestrator also sets the ownership of its own processing as the ambient one before every step of the runtime iterator, so two processings of one run inside one process (a stalled worker and a new dispatch in the same process) each use their own token. Code that no orchestrator drives (a delegated child's own run id, a runtime used directly) falls back to the registry, where the newest registration for a run id wins. Give each node of an in-process simulation its own registry, as the resilient runs example does.
- Stores and decorators written before fencing get the default behavior (the write goes through, `true`). A decorator around a bus, run store or checkpoint store must override `TryPublishAsync` and `TryFenceAsync`, `TryRecordHeartbeatAsync` and `TryCompleteAsync`, or `TryUpsertAsync`, and forward them, or it bypasses the fencing of the store it wraps.
- The Redis bus fence key (`lari:run:fence:{runId}`) and the lease counter (`lari:lock:epoch:{resource}`) expire 24 hours (`Lari:Redis:EventBus:FenceRetention`) after the last accepted write or acquisition. A counter that is missing (it expired, Redis restarted without persistence, a flush) is seeded from the Redis clock in microseconds, above every earlier token (earlier tokens are small increments or older time seeds), so a new holder is never refused as stale because of a lost counter; the protection against a worker that stays frozen for longer than the retention lapses with the fence key.
- Redis Cluster is not supported by the Redis adapters for leases and events: the lease script (lease key and epoch counter) and the publication (fence key, run stream and feed partition) each touch several keys in one script, and the key names are not hash-tagged, so a cluster would answer `CROSSSLOT`. This affects every lease, not only run leases.
- `IAgentRunEventStore` (the archive) is not fenced by itself: it is fed by the events the bus accepted.
- The Lua scripts and the MongoDB and PostgreSQL statements are covered by shared contract tests that run against a live server only when `LARI_TEST_REDIS`, `LARI_TEST_MONGO` and `LARI_TEST_POSTGRES` are set (the in-memory stores run them on every build), and by offline checks of the documents and scripts the adapters send.

Tool-call idempotency via `IRunStepIdempotencyStore` prevents duplicate execution when a step is retried: `TryBeginAsync` returns `false` if the step was already started, and the cached response from `GetAsync` is returned instead. The runtime uses the `IRunStepIdempotencyStore` the host registered (PostgreSQL, MongoDB or in-memory), so the protection holds across nodes. Completed step rows are kept until something removes them; the optional `RunStepStoreCleanupService` does it on a schedule (`Runs:StepStore:CleanupEnabled`, off by default; `Runs:StepStore:RetentionDays`, default 7; `Runs:StepStore:CleanupIntervalMinutes`, default 60). It is registered by `AddLariAgentExecutionRuntime` only when enabled, and needs the host's `IRunStepIdempotencyStore`.

## Multi-agent delegation

Agents can delegate work to other agents listed in
[`AgentDefinition.DelegationTargets`](../core/agents-and-runs.md#agentdefinition).
The runtime exposes each allowed target as a synthetic function
`delegate_to_<agent_name>` that the model can invoke like any other tool.

The function name always matches `^[a-zA-Z0-9_-]{1,64}$`, which every provider requires (one bad name makes the provider
reject the whole request). `ToolFunctionName.Normalize` folds accents (`Atenção` becomes `atencao`), turns any other
character into `_`, collapses and trims `_` and cuts to 64 characters. Two agents that normalise to the same name get
`_` plus the first 8 characters of their id appended. Agent names themselves are not changed.

A delegated child has no chat session and receives no history, but its **file tools open the workspace of the session it
descends from** (`AgentRunRequest.WorkspaceSessionId`, copied to `ToolInvocationContext.WorkspaceSessionId` by the model loop and
restored from the root run when a paused child resumes; same tenant and user). That is how a child with `read_file` reads a long
chat message the parent saved as a file ([Long input as a file](long-chat-input.md)). It is the same directory as the parent's, so
a child's `write_file`, `delete_file` and spilled tool output also land in the parent's session workspace, not in the shared
"no session" directory they used before. Only the model loop sets it: a deterministic plan and the CLI gateway keep their own
context.

### Delegation flow

1. The model calls `delegate_to_<agent>`.
2. `ExecuteDelegationAsync` validates:
   - The target is in `DelegationTargets`.
   - `DelegationDepth` does not exceed `RuntimeLimits.MaxDelegationDepth`.
   - No cycle exists in `DelegationChain` (including self-delegation).
   - The parent has not exceeded `RuntimeLimits.MaxChildAgents` in the current turn.
3. The input of the child is the task text, unchanged, unless the host registered an `IDelegationInputFormatter`, which returns the child input from ids, names and the task (see [Shaping the delegation input](default-agent-orchestration.md#shaping-the-delegation-input)). A formatter failure ends only this delegation with the stable result `Delegation input could not be prepared.` and no child is created.
4. A child run is created with `RootRunId`, `ParentRunId`, and updated `DelegationChain`.
5. The child run executes recursively via `RunAsync`, inheriting cancellation and budget validation from the parent.
6. `DelegationStarted` and `DelegationCompleted` events are emitted with correlation IDs (`RootRunId`/`ParentRunId` stamped on all descendant events).
7. The child result is returned to the parent as a [`DelegationOutcome`](../core/agents-and-runs.md#delegationoutcome).
   An exception while the child runs, or while its events are forwarded, ends the child `Failed` and reaches the parent
   as an error result (`Delegation failed.`) with an `isError` `DelegationCompleted` event; the parent keeps running. The
   exception text goes to the log and to the child's own `RunFailed` event, not to the model. A cancellation of the
   parent still propagates.

The link between a child and its parent is durable. A child run's stored record carries `ParentRunId`, `RootRunId`,
`DelegationDepth`, `DelegationChain` and the parent's provider settings, written when the child is created. When a child
that paused for approval is approved and resumed on a node that did not start it (after a restart, or on another
replica), the runtime reads the parent from the stored record, rebuilds the child's answer from its event log and resumes
the parent with it. No node keeps process-local state about the delegation: when a child finishes before its parent has
recorded its pause, each side looks at the other's stored state (the parent at the child's terminal state, the child's
side at the parent's waiting state) and a conditional transition from `WaitingForApproval` to `Running` lets exactly one of
them continue the parent. With the orchestrators' continuation dispatcher registered, the parent is not run inside the
child's call: it continues as its own dispatch (see [Distributed orchestration and
recovery](#distributed-orchestration-and-recovery)). A child has no session of its own, so its paused transcript is stored in the child's own checkpoint (see
[Approval flow](#approval-flow)) and any node over the same run store can resume it.

A client can follow one child live by opening the run hub (`SubscribeRun`) with the child's own run id: history and the live
tail are read from the root's stream and filtered to the events of that child (`SourceRunId` equal to the child), so the
client receives that child's updates in order without reconnecting; subscribing by the root id still delivers everything.

### Delegation from a deterministic plan

A deterministic plan delegates through the same coordinator as a model-driven delegation (`ExecuteDelegationAsync`), so
there is one delegation path with the same edges, tenant and access checks, depth limit, cycle check, `MaxChildAgents`
limit and child tracking. A step names its target in one of two ways:

| Step | Resolves to |
| --- | --- |
| `delegate_to_<name>` | The function name the model would be offered for that target (see above). |
| `agent_<Name>` | The older alias: the agent's name with spaces replaced by `_` (`agent_Risk_Team` for `Risk Team`). Deprecated; kept so existing plans keep working. |

The step's argument object carries the task as `input` (or `task`); other fields are ignored. For example
`tool-seq:agent_Risk_Team|{"input":"Check card 4411"}`.

Rules that differ from an ordinary tool step:

- The target must be in the plan's agent's delegation targets (`DelegationTargets`, first-level agents or auto delegation)
  and enabled in the caller's tenant, and the caller must be allowed to run it. Any other name gets the error result
  `Tool '<name>' is not enabled for agent '<agent>' in this run.`; an agent the caller may not run gets
  `Authorization denied: the requesting user is not permitted to execute delegated agent '<name>'.`
- The child run is `Deterministic` too (its input is the plan the step carries), has no session (the parent's chat session
  is never passed to it), and is linked to the parent (`ParentRunId`, `RootRunId`, `DelegationChain`, `DelegationDepth`).
- A child that does not complete (failed, cancelled, over budget, depth or cycle refused, over the child limit) gives an
  error result; the parent's plan continues with its other steps. A deterministic child cannot wait for an approval, so a
  step that needs one is refused inside the child like any other plan step.
- The events of the children appear in the parent's event stream, as they do for a model-driven delegation:
  `DelegationStarted`, `DelegationCompleted`, the child's own events (their `RunId` is the child's) and a copy of each
  non-terminal child event stamped with the parent's `RunId` and the child in `SourceRunId`. A host that counts events of
  its own run (for example `ToolCallCompleted` or `RunFailed`) must keep only the events with `RunId` equal to the run it
  started and no `SourceRunId`.
- Delegation steps are not recorded in the run-step idempotency store (the model loop's delegations are not either): a run
  that is started again from the beginning runs its delegations again.

Agents are not registered as tools: `InMemoryToolRegistry` lists no `agent_*` descriptors, and `DefaultToolInvoker` runs registered tools only (`agent_*` there is "not registered or no longer
available"). An agent that names `agent_<Name>` in its `Tools` list is not offered that tool to a model; it must list the
agent in `DelegationTargets` instead, and the model then gets `delegate_to_<name>`.

Configure delegation targets when creating an agent programmatically:

```csharp
var specialist = AgentDefinitions.CreateDefault(
    name: "specialist",
    description: "Handles specialized queries",
    systemPrompt: "...");

var orchestrator = AgentDefinitions.CreateDefault(
    name: "orchestrator",
    description: "Routes work to specialists",
    systemPrompt: "Delegate specialized tasks to the specialist agent.",
    delegationTargets: [specialist.Id]);
```

## Run cancellation

The runtime supports cooperative cancellation through `IRunCancellationStore`.
When a cancellation is requested, `RunCancellationWatcher` cancels the
orchestrator's local `CancellationTokenSource`, causing the run to transition
to `Cancelled`.

Implementations: `InMemoryRunCancellationStore` (single-node) and
`RedisRunCancellationStore` (cross-node). The reference API exposes
`POST /api/lari/runs/{runId}/cancel`; it authorizes the tenant/owner, rejects
terminal runs with `409 Conflict`, records the cancellation request, and lets
the owning orchestrator perform the cooperative state transition. A run that is
`WaitingForApproval` has no owner polling the store, so the endpoint ends it
directly through `IAgentRuntime.CancelWaitingRunAsync` and answers `200`.

A run that is cancelled ends `Cancelled` with exactly one `RunCancelled` event, whether the cancellation arrives between
two events, in the middle of a model stream or inside a tool call. A failure after the run was accepted (a model stream
that throws, a store or the event bus that fails) is reported as a `RunFailed` event and a `Failed` run, not as an
exception that leaves `RunAsync`. `RunAsync` still throws when no run exists yet (for example an unknown agent or an
unavailable execution backend), and a run that is waiting for approval keeps its state.

The same holds when the person's cancel request lands while the model is still streaming text: the orchestrators write the
checkpoint of a progress event under the host's own token, not under the processing token that the request has just
cancelled, so the cancel ends the run as `Cancelled` with `RunCancelled` and never as `RunFailed` ("The operation was
canceled."). The distinction is unchanged: the run time limit (`MaxExecutionDuration`) ends the run `TimedOut` with `RunFailed`, and a
host shutdown or a lost lease writes nothing about the run.

A cancellation request never outlives the processing that observed it. When processing ends without a terminal event and
a request is still pending, and the run is `WaitingForApproval` (it paused just as the request arrived), the orchestrator
cancels the waiting run; either way the flag is cleared, so a later approval cannot resume the run into an old request.

## Fault-injection matrix

`FaultMatrixTests` (in `Lari.AI.Runtime.Tests`, folder `Agents/Execution/Faults`) drives the run loop through failures
with a scripted model and states, for every row, the same three invariants (`RunInvariants.AssertHold`):

1. The run exists and is terminal, or is waiting for approval.
2. A terminal run published exactly one terminal event (`RunCompleted`, `RunFailed`, `RunCancelled`, `BudgetExceeded` or
   `ContextLimitExceeded`); a run waiting for approval published none.
3. The sequence numbers of the run's events strictly increase in publish order.

The matrix runs against decorators that fail on demand: `FaultyRunStore`, `FaultyRunEventBus` and `FaultyChatMessageStore`
wrap an inner store and consult a `FaultPlan` first. A plan throws on the Nth call of a member, and can also throw
a cancellation for any call made with an already cancelled token.

A row is added by the change that makes it pass.

Lease and fencing rows need two workers, which the single-run decorators above cannot give, so they live in `RunFencingTests` (`Runs/Orchestration`): two orchestrators with their own runtime and ownership registry over shared in-memory stores, an epoch-issuing lock whose lease the test expires, and a recovery sweep on a manual clock.

| Row | Expected |
| --- | --- |
| Lease taken over while the first worker is inside its model call, first worker then answers | Its publish is refused, `RunLeaseLostException`, one `RunStarted` published, run not finished, checkpoint unchanged at the new token |
| Recovery takes the lease and fails the run, first worker then answers | `RunStarted`, `RunFailed` with sequences 1 and 2; the first worker publishes nothing and stops |
| Duplicate dispatch of a finished run | No events, nothing published, checkpoint last sequence and last event unchanged |
| Checkpoint store already holds a newer token | The worker stops before the model runs, nothing published |
| Run store already holds a newer token | The worker does not take the run, its lease is released |
| Two processings of one run in one process, sharing one ownership registry | Each uses its own token: the first is refused after the second took the lease, and stops |
| Lock service without tokens | Every write is unfenced; stored tokens stay 0 |

The shared contract tests (`RunCheckpointStoreContractTests`, `RunStoreContractTests`, `RunEventBusFencingContractTests`, `DistributedLockFencingContractTests`) state the store side of each row for every adapter.

The [resilient runs example](../examples/resilient-runs.md) applies the same three invariants to the lease, cross-node cancellation, approval resume on another node, recovery, a stopped node that comes back (now fenced) and injected faults of two in-process nodes over shared stores.

## See also

- [Core: Agents & Runs](../core/agents-and-runs.md) — the `AgentRun`/`AgentRunEvent` types this loop produces and transitions
- [Core: Ports & Store Interfaces](../core/ports-and-interfaces.md) — `IRunStore`, `IRunEventBus`, `IRunCheckpointStore`, `IDistributedLockService`
- [Security & Diagnostics](security-and-diagnostics.md) — `RuntimeLimits` defaults
- [Persistence](../persistence/index.md) — MongoDB/Redis requirements for distributed mode
