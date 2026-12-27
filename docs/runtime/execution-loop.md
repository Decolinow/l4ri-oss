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
7. **Tool Handling**: If the model requests a tool, the runtime validates required parameters, checks authorization via `ILariAuthorizationService`, runs the registered `IToolPreflight` checks, checks approval gates (for `ToolRisk >= Destructive`), and invokes via `IToolInvoker`. A call whose id is blank, or repeats an id already used in the same round, gets an id of its own (`call-<iteration>-<index>`) before the round is stored, so every call runs once and gets its own result.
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
4. **Preflight.** Every registered `IToolPreflight` whose `AppliesTo(tool)` is true checks the arguments against the state of
   the system (an unknown campaign id, a deleted record), so a call that cannot succeed is refused before a person is asked to
   approve it. See [Pre-approval validation](#pre-approval-validation).
5. **Approve.** A tool that needs approval needs a decision. The model loop pauses and asks; a plan, the CLI bridge, a hook
   and a placeholder cannot wait, so they refuse the call.
6. **Limit.** Per-tool `MaxConcurrency` and `MaxCallsPerMinute` (see [Per-tool limits](#per-tool-limits)).
7. **Invoke.** With the per-tool time limit (`MaxIndividualToolDuration`). A failure comes back as a result with the
   exception, it is not thrown.
8. **Bound.** The result is truncated, or saved to a file and replaced by a short message, like every tool result.
9. **Record.** The outcome is stored in the run-step store under the tool-use id, so a repeated call of the same step
   returns the recorded result and a concurrent duplicate is refused. A call that belongs to no run is not recorded.

### Pre-approval validation

`IToolPreflight` (`Lari.AI.Core.Tools.Ports`) is an additive port: `AppliesTo(ToolDescriptor)` and
`CheckAsync(tool, context, cancellationToken)`, returning `ToolPreflightResult.Valid` or `ToolPreflightResult.Reject(code, message)`.
Register any number of implementations in dependency injection as `IToolPreflight`; the registered pipeline picks them up. With
none registered nothing changes.

- **Where it runs.** After the schema check and the authorization (a caller who may not use the tool learns nothing about the
  data) and before the approval stage, for every origin. A call that a reviewer has already rejected skips it. When an approved
  call resumes it runs again, because the state may have changed while the call waited.
- **What a refusal looks like.** The same shape as a failed schema check: the call is not run, the run is not paused, no
  `ApprovalRequested` is published, the model reads the preflight's message, and the `ToolCallCompleted` event and the result carry
  the preflight's own `errorCode` (for example `campaign_not_found`) with `retryable: false`. `PreparedToolCall.ErrorCode` holds it
  and `Status` is `InvalidArguments`. The first refusal wins; later preflights are not asked. The span and the metric of the call
  keep the generic `invalid_arguments` outcome, so a tool-defined code cannot raise their cardinality.
- **Fail closed.** A preflight that throws refuses the call as `preflight_failed` with a fixed message that does not repeat the
  exception, so nobody is asked to approve a call that could not be checked. Cancellation is passed on.
- **What to write.** A preflight must be read-only, fast and idempotent, and its message short and safe to show to the model.
  A runtime built by hand (`new InMemoryAgentRuntime(...)` without a `toolCallPipeline`) has none; build a
  `DefaultToolCallPipeline` with `preflights:` and pass it in.

### Per-tool limits

The limit stage refuses a call that would exceed the tool's `MaxConcurrency` or `MaxCallsPerMinute` for its tenant before the
step store is touched, so a retry of the same call can still run. The result is `Limited` with `rate_limited` and
`IsRetryable`. Without Redis the limiter is in memory (`IToolCallLimiter`, default `InMemoryToolCallLimiter`): with several nodes the
effective limit is multiplied by the node count. `AddLariRedisDistribution` (or `AddLariRedisToolCallLimiter`) registers
`RedisToolCallLimiter`, which keeps the per-minute window and the calls in flight in Redis, so the limit holds across
replicas; the place of a call whose process died lapses after 15 minutes, and while Redis does not answer (100 ms) each
replica counts for itself again.

### Calls asked together

When the model asks for several tools in one round, the leading read-only calls (inline, not paid, no approval needed) are
prepared in order and then run together, up to `MaxParallelToolCalls` at a time (set it to 1 to run every call in order). The
first call that writes, needs a decision, costs money, delegates, asks the user or runs in the background ends that group,
and it and everything after it run one after the other as before. The events, the results sent back to the model and the
checkpoint keep the order the model asked, whatever order the calls finish in; a round that pauses or stops early cancels the
read-only calls that were still running, and they run again when the round resumes.

### Delegations asked together

When the model asks for several delegations in one round, the leading delegation calls start together, up to `MaxParallelDelegations` at a time
(default 3; 1 runs them one after the other). Each call is checked in the order it was asked (target, permission, `MaxChildAgents`, depth,
cycle) and the children that pass run at once; the first call that is not a delegation ends the group. The events of the children reach the
stream as they are produced, so they interleave, but the results sent back to the model and the checkpoint keep the order the model asked.
The children share the tree-wide budgets (`MaxRootToolCalls`, cost, paid calls) and the depth limit, and a cancelled parent cancels every child.

The round goes on when every child of the group has finished or paused. If a child waits for an approval or an answer, the parent pauses
too, and its checkpoint keeps the whole group: the results of the children that finished are in `CompletedCalls` (they are not delegated again),
and every child still waiting is listed, the first in `WaitingForDelegation` (the run's state follows it) and the rest in `SiblingDelegations`.
When a waiting child ends, its result joins `CompletedCalls` (together with any other sibling that has ended by then) and the parent keeps
waiting for the remaining ones; when the last one ends the parent continues and the model sees all the results in the order asked.
Approving or answering through the root run finds the child that holds the call (`DelegatedApproval.ResolveAsync`). Cancelling a waiting parent
cancels all the children it waits on. There is no per-agent switch: `MaxParallelDelegations = 1` turns the behaviour off for the whole host.

### Error codes

A result that is not a success carries `ToolInvocationResult.ErrorCode` and `IsRetryable`, and the `ToolCallCompleted` events
of the model loop and of plans carry them as the additive `errorCode` and `retryable` keys:

| Code | When | Retryable |
| --- | --- | --- |
| `tool_not_visible` | the name was not offered, or no descriptor is available | no |
| `invalid_arguments` | schema validation failed | no |
| a preflight's own code, or `preflight_failed` | a registered `IToolPreflight` refused the call before approval, or could not check it | no |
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
   `arguments` (what will be invoked after approval, in the same shape, redacted and bounded: see below), `argumentsTruncated`,
   `argumentsTruncatedFields`, `argumentsSummary` (the one-line summary), `risk`, `requiresApproval` and the tool's `description`.
   When the request is repeated for a run that is still waiting, the event is rebuilt from the saved checkpoint and carries
   `toolCallId`, `toolName`, `arguments`, `argumentsTruncated`, `argumentsTruncatedFields`, `argumentsSummary` and the approval requirement.

   `arguments` is what the approver sees, so it is redacted: the value of any field whose name looks sensitive (password, secret,
   token, api key, access key, connection string, authorization, credential, private key, cookie, signature) is `***` at any depth,
   bearer tokens, API-key and JWT shaped strings and `name=value` credentials (`Password=`, `Pwd=`, `AccountKey=`) inside text are
   replaced, every string value is cut to 16,384 characters and the string values of the whole object to 65,536 characters, and nesting
   is kept to 16 levels. A cut value ends with `…[truncated]`; `argumentsTruncated` is `true` and `argumentsTruncatedFields` lists the
   paths (`sections[2].body`). A call of a `Destructive` or `Privileged` tool whose arguments were cut cannot be approved (the
   approval is refused with 409, the call stays paused and can be rejected), because part of what would run was never shown; a `Write`
   call can, with the warning. A tool whose arguments are secret as a whole sets `HideApprovalArguments` on its descriptor (or
   `[LariTool(HideApprovalArguments = true)]`): its event carries `arguments: null` and only the summary. The arguments are never
   written to logs or telemetry, and the webhook event `approval.requested` carries ids only.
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

- **System text.** Built once per run (agent prompt, placeholders, knowledge-base line, delegation protocol). Placeholders such as `{{date}}` and `{{time}}` are resolved once per run (today's date reaches the agent only when the prompt author writes the placeholder: the runtime never adds it on its own), so they do not change between rounds; they do change between two turns, which changes the system text of the later turn.
- **Instructions that change between turns.** With `AnthropicOptions.MidConversationSystemMessages` (off by default) and a model that takes mid-conversation system messages, a session stores the system text it started with (`system_base`) and keeps sending it. A changed prompt template (agent prompt, active skill, knowledge line) is added after the user message as a `role: "system"` message and kept in the history; a date placeholder is evaluated once per conversation, as is any other placeholder while the template stays the same. A changed effort level goes as an empty system message with `output_config.effort` while the top-level value stays. Both records are hidden from the history shown to the person. Not used for batch runs or runs without a session.
- **Tools.** Resolved before the first round. After a tool round that read a skill, the list is rebuilt with `AppendOnlyTools`: tools already offered keep their position and definition, the skill's tools are appended at the end (after the delegation functions), and a tool that is no longer offered is dropped. A later run of the same chat session builds its first list with the active skills' tools last, in the order of first activation, so it equals the list the earlier turn ended with ([Skills stay active for the whole conversation](../skills/conversation-activation.md)). Before this rule, a skill's tools were inserted before the background query tools and the delegation functions, which moved them.
- **Recalled memory.** The `<DURABLE_MEMORY_CONTEXT>` block is built once per new turn, added to the in-run messages before the user message and stored with the turn as a user-role record whose `Metadata["lari.message_kind"]` is `recalled_memory` (`ChatMessageKinds`). The next round and every later turn load it from the history and resend the same text. Earlier, the block was only in memory, so the history of the next turn lacked it and the signed blocks of the earlier turn no longer matched. The conversation history endpoint (`GET /api/lari/sessions/{id}/history`) and the external CLI bridge skip these records; histories written before this change simply have no such record. The record also keeps the ids of the memories it was built from (`Metadata["lari.memory_ids"]`, a JSON array): when the history is loaded, a block whose memory was deleted (the user deleted it, an erasure or the retention sweep; the memory audit entry is marked deleted) is dropped and not resent, through `IMemoryContextInjector.AreStillRecallableAsync`. A memory the audit store does not know keeps its block.
- **Withheld skill tools.** A client that answers `GetService(typeof(Func<string?, bool>), "lari.tools.deferred")` with `true` for the model (the Anthropic client does with `AnthropicOptions.MidConversationToolChanges`, off by default, on `api.anthropic.com`, for Claude Opus 4.8 and later Opus, Sonnet 5.5 and later, Haiku 5.5 and Fable) replaces the rule above for skill tools. Every tool a bound skill can grant is declared from the first request with `defer_loading`, so the list does not change when a skill is read. The runtime records the newly granted names on the `read_skill` round's tool result (`lari.tool.additions`, stored with the turn), and the client sends a `role: "system"` message with a `tool_addition` block per name right after it, with the beta header `inline-tools-2026-09-15`. The signed reasoning is kept. A tool the model may not use is still refused by the tool pipeline. If the result that offered a tool is compacted away, or for a pre-activated skill, the tool is declared without `defer_loading`; a tool the caller may no longer use is left out of the list. Either is a change of the list, handled like any other. An agent that also uses tool search (`ExposureMode=Deferred`) declares none of them early, because the search would find them before the skill is read: once read, they are appended at the end of the list with `defer_loading` and offered by name, which the API does not count as a change. Other clients and models, and a reserve model that cannot withhold tools, keep the behaviour above.
- **Compaction.** Under the budget nothing is rewritten. A compaction pass rewrites the history, which is an expected, explicit break of the prefix, and it is kept to the smallest possible one: the summary is a user message (tagged `Metadata`/`AdditionalProperties["lari.message_kind"] = "compaction_summary"`, never persisted), so the `system` text is identical before and after a pass; a pass that fires compacts to `CompactionTargetRatio` (0.60), not to the trigger (0.85), so the next rounds append without compacting again; and the runtime clears the signed thinking payload (`ThinkingReplay.Reset`) of every message it keeps after each pass, proactive or reactive, and after a compaction of the loaded history. The client therefore sends no stale block in that request or in any later one; the blocks the model produces after the pass are signed for the new prefix and replay normally. An in-run compaction is not stored; between turns the history changes only when a new [conversation summary](#long-conversations) is written. See [Context compaction](#context-compaction).

The test `PrefixStabilityCompactionTests` drives the runtime through a tool loop with large results and a model that signs every turn: the `system` text is the same in every round, no signed block from before the compaction is sent in that round or the next ones, and the rounds after it are append-only. The test `PrefixStabilityTests` (`Lari.AI.Runtime.Tests`) drives the runtime through three rounds with memory on and a skill read in round 1 (with and without delegation targets) and asserts that round n+1 equals round n plus the new messages, with the earlier tools first in the same order; a second test covers the next turn of a session. The Anthropic side is covered by `AnthropicPrefixStabilityTests`. If a prefix still differs, the Anthropic client repeats the request once without the thinking blocks, flags the response with `lari.anthropic.thinking_blocks_dropped` and increments the counter of the same name (label `reason="binding_mismatch"`); zero is the expected value on the normal path. Whether Anthropic accepts an assistant tool-use turn without its thinking block while thinking is enabled, and the cache hit ratio before and after, are measured live.

### Recalled memory as a tool result

Memory can hold text that was written from untrusted content. By default the recalled block is user text; a host can deliver it as a tool result instead, which a model treats as data:

~~~csharp
services.AddSingleton(new MemoryRecallOptions { DeliverAsToolResult = true });
~~~

With it, an agent with automatic recall is offered `recall_memory` from the first round (so the tool list does not change later), and a turn that recalls something adds, after the user message, an assistant call to `recall_memory` that the runtime writes itself and its result holding the same block. Both are stored with the turn as `recalled_memory` records: they are hidden from the history, dropped together when a memory is deleted, and left out of summaries, like the text form. Histories stored in the text form are still read. A call the model makes itself is answered by the same search, under the same scope and guard, and is not counted as a tool call.

The option is off by default because it changes what the model sees. Measure your evaluations before and after, and check your provider first: one that requires signed reasoning before every tool call refuses a call the model did not write.

## Reserve models

`AgentDefinition.FallbackModels` lists reserve models in order (`ModelId`, and `ChatClientName` when the reserve lives on another provider). The list is empty by default, which keeps the fallback off. The loop switches to the next reserve model only when a model call fails before it produced any text or tool call and `ProviderFallbackPolicy` says the provider cannot serve it: a `LariException` of category `ModelUnavailable`, `RateLimited` or `ProviderQuotaExceeded`, an `HttpRequestException` without a status, with 408/429 or 5xx, or a stream idle timeout. Validation, authentication, context-length and budget failures never switch, because the same request fails the same way on any model. With `RuntimeLimits.FallbackOnRefusal` (`Runtime:Limits:FallbackOnRefusal`, off by default) a refusal (finish reason `ContentFilter`) that arrives before any text or tool call also switches, except the Anthropic categories `general_harms` and `reasoning_extraction`; the usage of that refused attempt is not recorded.

The direct Anthropic client also asks the API to retry a refusal itself (`fallbacks: "default"`, beta `server-side-fallback-2026-07-01`) on the models that accept it when `ServerSideFallback` is `true` (off by default, because it changes which model answers). It sends this only to `api.anthropic.com` and never in a batch. The returned `fallback` block is replayed in place on later requests, the response carries `lari.anthropic.fallback_model`, and the ledger prices the model that answered. The declined attempt inside the API call (`usage.iterations`) is not priced separately.

On a switch the runtime clears the signed reasoning payload of every message (`ThinkingReplay.Reset`, a signature is bound to the model that wrote it; the readable text stays) and replays the same request to the reserve client. The usage event, the ledger row and the session model breakdown carry the reserve model's provider and name (the usage message ends with `Reserve model: provider/model`), so billing and pricing use the model that answered. The next model call of the run starts again with the main model.

Not covered yet: there is no common retry policy in the core (each provider adapter retries on its own, and the fallback starts when that is exhausted), a failure after the first chunk still ends the run, and the pre-call budget hold and the unpriced-model check use the main model.

## Context compaction

### Long conversations

A run sends the whole stored conversation, up to the context window of the model it uses: the input budget is the window (the
provider's model list, or `Runtime:Context:MaxInputTokens`) minus the reserved output, and the tool definitions and system
prompt are taken from it first. It is worked out for every run, so changing the model in the middle of a conversation changes
the budget with it.

When the history plus the new input passes `HistorySummaryTriggerRatio` (80%) of that budget, the older turns are summarized
by one model call (the `SummarizationChatClientName` client when set, otherwise the model of the run), and the recent turns,
`HistoryKeepRatio` of the budget, stay verbatim. A history too large for one call is summarized in pieces. The summary is
stored as a message of the session, hidden from the history people read, and later turns load it in place of the messages it
covers; the next summary builds on it. The call is billed and gated by budgets as the `ContextSummarization` purpose of the
run. The run publishes `ContextCompacted` with `historySummarized: true`, and the web chat shows one line saying that older
messages were summarized.

From `HistorySummaryBackgroundRatio` (65%) on, the same summary is written while the turn goes on, without the turn waiting for
it, so a later turn finds it ready. The prompt catalog keys `core.history-summary` and `core.compaction-summary` replace the
built-in summary instructions.

Each new summary rewrites the one before it, so detail can fade over a long conversation. With
`Runtime:Context:SectionedSummaries` (default false) the summary is kept under fixed headings, its entries are carried over as
written, and one over its size loses its least important section.

If the call fails, is refused by a budget, or `SummarizeHistory` is off, nothing is stored and the history is sent as it is
while it fits. A history that does not fit, or exceeds a configured `MaxHistoryTokens` or `MaxHistoryMessages`, is shortened
by the compaction below, and the run publishes `ContextCompacted` saying how many messages were left out. The context block
of a long conversation changes only when a new summary is written, so a provider prompt cache keeps matching its prefix
between summaries. Runs of an external CLI agent still load the last 50 stored messages.

### Messages inside a run

Before every model call, the assembled message list is passed through an
`IContextCompactor`, resolved per call from `RuntimeContextOptions` /
`RuntimeContextBudget` (character-ratio token estimate by default; a
chat client that implements `ITokenCounterSource`, such as the Anthropic one
with [`ExactTokenCounting`](../providers/index.md#token-counting), gives a more
accurate count). Four strategies exist, selected via `RuntimeContextBudget.Strategy`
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
  With `Runtime:Context:UnifiedSummaries` (default false) this summary follows
  the rules of the history summary above: its instructions and time limit, its
  size handling, an earlier summary folded in as the previous one, and the
  results of the memory tools left out.

#### Server-side context

`ServerCompaction` and `ClearToolUses` are opt-in and leave the shortening to Anthropic's API, so the transcript is never
rewritten and the model keeps its earlier signed reasoning. Choose them globally (`Runtime:Context:Strategy`) or per model
(`Runtime:Context:Models:<key>:Strategy`). They apply to the Anthropic provider on `api.anthropic.com` with a model that
supports them; any other provider, host or model runs with `Extractive`, and the history summaries above keep working.

- **`ServerCompaction`** (beta `compact-2026-01-12`): the API summarizes older messages and returns a compaction block,
  which is stored with the turn and sent back. The runtime records a context-compacted event, and the summarizing step's
  tokens are included in the usage of the call. The trigger is 150,000 input tokens, or the input budget times
  `CompactionTriggerRatio` when that is lower, never below 50,000; `Runtime:Context:ServerCompactionTriggerTokens` sets it instead. The request gives
  its own summary instructions, which tell the model not to call tools.
- **`ClearToolUses`** (beta `context-management-2025-06-27`): the API replaces old tool results with a placeholder and
  keeps the last three. The trigger is 100,000 input tokens, or the input budget times `CompactionTriggerRatio` when lower.

While one of them is in effect the runtime writes no history summary, and its own compaction runs only when what the
provider still reads does not fit the input budget. Each request still carries the whole transcript.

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
approximate — `IContextLengthExceededDetector` recognizes the failure, and the runtime retries
with a tighter compaction target (at most 70%
of the budget, and 70% of what was just sent besides the system prompt, so older history is dropped even when the estimate says the
request fit), up to `RuntimeLimits.MaxContextCompactionRetries` (default 2) times. The reactive pass never cuts the system prompt, nor
a current message the estimate says fits: when that is the only way left, the run ends at once with `ContextLimitExceeded`. That
message, and the one after retries that could not shorten anything, gives the estimated sizes of the instructions, tool definitions
and conversation. A retry is
only attempted if nothing from that model-call attempt has been streamed
to the caller yet, so a partial response is never silently replayed. Once
retries are exhausted, the run emits `ContextLimitExceeded` and completes
as `AgentRunState.Failed` instead of the provider exception propagating
unhandled.

The chat adapters classify a refused request as `ContextLimitExceeded` from the HTTP status (413), the
provider's error code where it sends one and otherwise the message text (`ContextOverflowMessage`). The
default detector trusts that category, leaves rate limit, quota and authorization failures alone, and reads
the text of the other exceptions, so a chat client of your own is recognized by the common wordings. A host
whose provider words it differently registers its own `IContextLengthExceededDetector`.

Some servers never refuse: they drop part of the prompt and answer normally, so there is nothing to
recognize. That is the default of Ollama, and an option of LM Studio (its context overflow policy) and of
OpenAI Responses (`truncation: "auto"`). Keep the window configured for such a model no larger than the one
the server really loads.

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

### Copies and continuation

`AgentDefinition.AllowSelfDelegation` and `AgentDefinition.AllowDelegationContinuation` (both off by default) each offer the agent one more function;
the continuation works for any child, a copy or a delegation target.

- `delegate_to_self(task, effort?, model?)` runs a child with the same definition, tools and permission ceiling, on the run's provider. `effort`
  never exceeds the agent's own (medium when it sets none). `model` is offered only for the entries of `SelfDelegationModels`. The copy is not
  offered `delegate_to_self` again.
- `continue_delegation(childRunId, message)` starts a new child run that carries the finished child's transcript, so it does not repeat its tool
  calls. Only a child of the same run whose agent is still a permitted target can be continued. The delegation result names the `childRunId`,
  and `DelegationStarted`/`DelegationCompleted` carry `continuesRunId`.

Both count toward `MaxDelegationDepth`, `MaxChildAgents` and the tree-wide limits, and each child has its own per-run limits. To make
continuation possible, the transcript of each child of an agent with `AllowDelegationContinuation` stays on its run after it ends (it holds prompts and tool results and
is deleted with the run). A transcript larger than `MaxPausedTranscriptBytes`, or a child that ended without completing its loop (cancelled,
timed out, provider error), cannot be continued.

### Delegation flow

1. The model calls `delegate_to_<agent>`.
2. `ExecuteDelegationAsync` validates:
   - The target is in `DelegationTargets`.
   - `DelegationDepth` does not exceed `RuntimeLimits.MaxDelegationDepth`.
   - No cycle exists in `DelegationChain` (including self-delegation, except the one copy of [an opted-in agent](#copies-and-continuation)).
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

A run also pauses when a model asks the user with `ask_user_question` (state `WaitingForInput`); see [Asking the user during a
run](user-questions.md).

### Approvals asked by a delegated specialist

The approval of a tool call that a specialist asks for belongs to the child run, and the root run waits on it
(`WaitingForApproval` with `WaitingForDelegation`). A person who only knows the root run decides through it: the approve,
reject and resume routes of `ApprovalsController` and the `AgentRunHub` methods (`ApproveTool`, `RejectTool`, `ResumeRun`) follow
the delegation waits from the run they were given to the run that holds the call (`DelegatedApproval.ResolveAsync`) and act on
that run. The privileged-call check and the audit entry describe the call of the child, not the delegation call of the root.

A rejection ends the specialist: it does not carry on with the other calls of its round and does not ask the model again, so a
model that keeps requesting the gated tool cannot pause the run a second time. The child ends `Cancelled` with
`data.reason = approval_rejected`, and the root run ends `Completed` with the final message `The approval of '<tool>' was
rejected by <user> (<reason>). '<agent>' stopped there, and nothing was run for it. ...`, streamed as its output and stored as
the assistant message. Nothing stays in `approvals/pending`. Cancelling a waiting child by an administrator is different: the
root continues with the cancellation as the result of its delegation call.

After an approval the specialist's events are mirrored onto the root run too. The root's history already carried what the
specialist did before it paused; when the approved child resumes (`ResumeAsync` of the child run) every event it produces from
then on that is not terminal (`ToolCallStarted` and `ToolCallCompleted` of the approved tool, its output, nested delegations) is
published again on the root run as a distinct delivery record (new `EventId`, the root's next sequence, `SourceRunId` = the
run that produced it), the way the delegation loop mirrors the first part. The events API and the trace of the root therefore
show that the approved tool ran and what it returned. The child's terminal events are not mirrored, the stream returned to the
caller of `ResumeAsync` is unchanged, and a failure to publish the mirror is logged and does not change the resume. A CLI
specialist (`ContinueCliRunAsync`) is not mirrored.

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

A run that no worker executes has nobody to read the request. If the endpoint cannot take the run's coordination lease
(`run_lock:{id}`), a worker owns the run and reads the request itself; when it can, the run is queued or its worker
is gone, and the endpoint ends it as `Cancelled` at once (`UnownedRunCancellation`) and answers `200`. The request is also
kept for 24 hours in the Redis store, and a worker that takes a `Created` or `Queued` run checks it before it starts anything,
so a request recorded while the run waited is honoured however long the wait was.

### Stopping the host

When the host receives the stop signal (SIGTERM), `RunDrainService` makes the run endpoint answer `503` (`server_stopping`,
`Retry-After: 5`) so no new run starts, and waits for the runs being executed in the background to finish for up to
`Lari:Runs:ShutdownDrainSeconds` (default 300, the default maximum duration of a run; `0` cancels at once). Runs that are
still executing after that are cancelled and end as `Cancelled` instead of being cut with the process. The pod's termination
grace period must exceed this time; the Helm chart sets 330 seconds and the host's shutdown wait to 315.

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

## Repeating a run from a step

`POST api/lari/runs/{runId}/fork` with `{ "fromSequence": 42, "message": "optional correction" }` starts a new run from a step of a finished one. The new run has its own conversation, a copy of the original up to that event, so the tools that had run by then are not run again; the original is not changed. The step must be a round boundary (`fork_inside_round` otherwise), and a conversation that no longer holds the steps answers `run_history_gone` (410). In the forked run every call that is not read-only asks for approval, even one approved before, including background calls and the calls of the runs it delegates to or continues (`AgentRunRequest.RequireApprovalForChanges`, stored with each run). A hook that changes something is refused, since a hook cannot ask, and a delegation to an external CLI agent fails. The response lists in `toolsRunAfter` what the original had already done after the step. The caller needs `lari.runs.fork` and `lari.runs.execute` and must own the run. Files saved in the original conversation are not copied. In the console, a finished run has "Redo from here" under each tool round of its trace, for users with both permissions.
