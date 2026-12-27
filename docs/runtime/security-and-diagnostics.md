← [Runtime](index.md) · [Documentation home](../README.md)

# Security & Diagnostics

## Runtime limits

Every run is governed by `RuntimeLimits`:

| Limit | Default | Description |
| --- | --- | --- |
| `MaxIterations` | 8 | Maximum model-call iterations per run. A run is one agent turn: each delegated child has its own count, and an agent can override it with `AgentDefinition.MaxIterations` (see [Per run, per agent and per root run](#per-run-per-agent-and-per-root-run)) |
| `MaxToolCalls` | 16 | Maximum tool invocations per run; per agent override `AgentDefinition.MaxToolCalls` |
| `MaxRootIterations` | none | Most model iterations the whole delegation tree of one root run may use. Absent means no tree-wide cap |
| `MaxRootToolCalls` | none | Most tool calls the whole delegation tree may make. Absent means no tree-wide cap |
| `MaxPaidToolCallsPerRun` | none | Most calls of tools marked `ToolDescriptor.IsPaid` the whole delegation tree may make; a call over the cap is refused with an error the model reads |
| `MaxRunCostUsd` | 5.00 | Ceiling in USD of the cost one root run may reach (model usage, the vision calls its tools and automatic image descriptions make, plus the `CostUsd` its tools report), counted across its delegation tree; `none` in configuration (`null` in a `with` expression) removes the ceiling |
| `MaxDelegationDepth` | 3 | Maximum child-agent nesting depth |
| `MaxParallelToolCalls` | 4 | Maximum concurrent tool invocations |
| `MaxParallelDelegations` | 3 | Maximum delegated children one round runs together; 1 runs them in order |
| `MaxExecutionDuration` | 5 minutes | Total run deadline (linked `CancellationToken`) |
| `MaxIndividualToolDuration` | 60 seconds | Per-tool invocation deadline |
| `ModelStreamIdleTimeout` | 5 minutes | Longest a model stream may stay silent (no chunk, counting from the request) before the call fails; zero means no limit. See below |
| `ModelCallRetries` | 1 | How many times a model call is repeated on the same model when the provider is unavailable or at its limit (the same failures that switch to a reserve model) and nothing of the answer was streamed yet; the reserve models are tried after the last repeat. Zero repeats nothing. The repeat is on top of the retries a provider client makes by itself |
| `ModelCallRetryDelay` | 1 second | Wait before the first repeat; each further repeat waits twice as long, at most 30 seconds, plus up to a quarter of random jitter; a `retry-after` the provider attached to its error is obeyed when it is longer (up to 60 seconds, beyond that the same model is not called again) |
| `OutputDeltaCoalesceInterval` | 50 ms | When above zero, answer text is published in batches: the first chunk at once, then what arrived within the interval (or 2,048 characters) as one event, always before a reasoning block, a tool call or the end of the stream. Zero publishes every chunk |
| `MaxChildAgents` | 8 | Maximum number of child agents |
| `MaxAutoDelegationTargets` | 20 | Maximum delegation targets offered to an agent that delegates to all visible agents (`AutoDelegateToAllAgents`) |
| `MaxContextCompactionRetries` | 2 | Maximum retries when a provider rejects a prompt for exceeding its context window — see [Execution Loop](execution-loop.md#context-compaction) |
| `MaxActiveSkillsPerConversation` | 8 | Most catalog skills active at the same time in one chat session (a skill read with `read_skill` stays active for the conversation; above the limit `read_skill` refuses); 0 keeps a skill for the run that read it only. See [Skills stay active for the whole conversation](../skills/conversation-activation.md) |
| `MaxPausedTranscriptBytes` | 1048576 (1 MiB) | Largest serialized model transcript, in UTF-8 bytes, that a run without durable chat history (a delegated child or a run without a session) may store in its checkpoint when it pauses for an approval; a larger transcript ends the run `Failed` (`data.reason = paused_transcript_too_large`) instead of pausing it — see [Execution Loop](execution-loop.md#approval-flow). Must be positive |

The host binds these from the `Runtime:Limits` configuration section when it calls `AddLariAgentExecutionRuntime`; a key
that is absent keeps the default above, and `TimeSpan` limits are written as `hh:mm:ss` (for example
`Runtime:Limits:MaxExecutionDuration = 00:02:00`). Every limit key is the property name:
`MaxIterations`, `MaxToolCalls`, `MaxDelegationDepth`, `MaxParallelToolCalls`, `MaxParallelDelegations`, `MaxExecutionDuration`,
`MaxIndividualToolDuration`, `ModelStreamIdleTimeout`, `ModelCallRetries`, `ModelCallRetryDelay`, `OutputDeltaCoalesceInterval`, `MaxChildAgents`, `MaxAutoDelegationTargets`, `MaxContextCompactionRetries`, `MaxActiveSkillsPerConversation`,
`MaxPausedTranscriptBytes`, `MaxRootIterations`, `MaxRootToolCalls`, `MaxPaidToolCallsPerRun` and `MaxRunCostUsd` (the three before `MaxRunCostUsd` are absent by default).
The environment form of a key is `Runtime__Limits__<Key>`. A negative value (and, for `MaxPausedTranscriptBytes`, zero) fails host start-up. A host that registers its own `RuntimeLimits` keeps it.

What a run ends as when it reaches a limit:

| Limit | State | Terminal event | `data.reason` |
| --- | --- | --- | --- |
| `MaxExecutionDuration` | `TimedOut` | `RunFailed` | `timed_out` |
| `MaxToolCalls` (or the agent's `MaxToolCalls`) | `Capped` | `RunFailed` | `tool_call_limit` |
| `MaxIterations` (or the agent's `MaxIterations`) | `Capped` | `RunFailed` | `iteration_limit` |
| `MaxRootToolCalls` | `Capped` | `RunFailed` | `root_tool_call_limit` |
| `MaxRootIterations` | `Capped` | `RunFailed` | `root_iteration_limit` |
| `MaxRunCostUsd` | `Capped` | `RunFailed` | `cost_limit` |

The model calls a tool makes on behalf of the run (the vision call of `analyze_image`, `analyze_images` or any tool that uses
`IImageAnalysisService`) are reported to the tool pipeline through `ToolModelSpend`. The pipeline adds their cost to
`ToolInvocationResult.CostUsd` and lists them in `ToolInvocationResult.ModelCalls`, so the cost ceiling counts them once, and the run
publishes one `UsageRecorded` event for each. A tool that sets `CostUsd` itself leaves those calls out of it. Calls whose model has no
USD price add nothing, so the ceiling is a lower bound for them. The automatic description of an attached image
(`DescribeOnAttach`) is counted from its own usage event, never twice.

A `repeated_tool_call` stop ends `Capped` too. The terminal event stays `RunFailed`; `data.iterations` and `data.toolCalls`
say how much of the limits the run used (a completed run carries them as well), and the histograms
`lari.run.iterations` and `lari.run.tool_calls` (tag `agent`) feed the "Run limits" row of the Agents and runs
dashboard. A capped run is not counted in `lari.agent.run_failures`.

### Task budget

`AgentDefinition.TaskBudgetTokens` (at least 20,000; `null` by default) is a budget of tokens for one run that the model is
told about, so it paces itself and ends with a partial result. It is advisory: nothing is cut at it. The Anthropic client
sends it as `output_config.task_budget` with the `task-budgets-2026-03-13` beta to the models that accept it (Claude Opus
4.7, 4.8 and 5.x, Sonnet 5.5 and 5.6, Haiku 5.5, Fable 5.x and Mythos); other models get a
`lari.anthropic.task_budget_unsupported` note, and batch calls send none. `remaining` is sent only after the runtime
compacted messages of the current turn. The runtime counts the output tokens and the tool results itself, and a run that
reached the budget and then finished ends `Capped` with a `RunCompleted` event and `data.reason` `task_budget`.

The failure message states the limit that was configured for the run that stopped (for example `Run stopped: tool call limit
(32) reached.`, with the agent's own value when it sets one), and `data.limit` carries the number.

A run that reaches one of these limits does not end with an empty reply. It makes one closing model call **without tools**
(`ToolMode` is `None`, and a tool call the model still makes is dropped and not executed) with a system notice that says which
limit was reached and asks for a final answer: what was done, which records were created or changed (with their ids), what is
missing and what the user can ask next. The call is billed and recorded like any other model call. That text is streamed as
output, stored as the assistant message of the session, and returned in `data.output` of the `RunFailed` event; a delegated
child that stopped this way hands it to its parent as the result of the delegation, so the parent can report it. When the
closing call fails or says nothing, the runtime writes the summary itself (the limit, and the tools that completed, with
`data.recordedWrites` naming the calls that changed data), so no assistant message is ever empty. The run still ends
`Capped`, and the tool-call checkpoint is cleared. The iteration limit applies when the model still asks for tools after the
last allowed iteration; a model that answers in time completes normally. A tool call that arrives after the tool-call limit
was reached, in the same round, is skipped: its result is an error that quotes the limit message, so the transcript stays valid.

The limit messages, the closing text the runtime writes when the closing model call gives none, and the closing message of a
run whose delegated approval a reviewer rejected, are English. A host writes
them in its users' language by registering an `IRuntimeNoticeLocalizer`: it receives a stable code (`RuntimeNoticeCodes`), the
English text and the arguments, and returns its own text or `null` to keep the English one. A localizer that throws is logged and
the English text is used.

### Per run, per agent and per root run

- `RuntimeLimits.MaxIterations` and `MaxToolCalls` count **per run**, and a delegated child is a run of its own with its own
  count. A run that pauses for an approval keeps its counts when it resumes.
- An agent can set its own `MaxIterations` and `MaxToolCalls` (`AgentDefinition`, both `null` by default, which uses the
  runtime's value). This is how an orchestrator that delegates gets more turns than the specialists it calls (for example 16
  and 12 against a global 8). Only the code definition carries them; the admin API does not edit them.
- `MaxRootIterations`, `MaxRootToolCalls`, `MaxPaidToolCallsPerRun` and `MaxRunCostUsd` count for the **whole delegation
  tree** of one root run, through `RootRunBudget` on `AgentRunRequest.RootBudget`, which a root run creates and every child
  shares. The counters are saved in the tool-call checkpoint when a run pauses and restored when it resumes, so an approval
  does not reset them. A child that is resumed on another node starts a new shared object from its own checkpoint.
- A tool marked `IsPaid` is counted against `MaxPaidToolCallsPerRun` when it runs, and a call over the cap is refused before an
  approval is requested. A tool reports what a call cost in `ToolInvocationResult.CostUsd`; the model cost comes from the
  priced usage of each model call (in USD). A call with no price adds nothing, so set a price for the model if the ceiling
  must count it.
- The host can pin a brand: `AgentRunRequest.BrandId` and `ChannelId` reach every tool call as `ToolInvocationContext.BrandId`
  and `ChannelId` (also for delegated children and after an approval pause), so a tool can enforce the brand without
  trusting an id the model typed.

A provider that stops sending after its headers would otherwise hold the run until `MaxExecutionDuration`. The idle timer is
armed before each read of the stream and reset by every chunk (a stream that keeps yielding is never cut, however long it
runs). When it fires the call fails with a `TimeoutException` ("The model did not answer for N seconds"), the run ends
`Failed` with a `RunFailed` event, and one warning is logged. A caller cancelling the run is not a timeout.

Logging of a failed model call: one entry per run. A provider or request failure (`LariException` of any category except
`InternalError`, such as `BudgetExceeded` from a 402, `RateLimited` or `InvalidRequest`) and an idle timeout are operational
events and are logged at Warning with the run id, agent, iteration and category, without a stack trace; any other exception is a
host fault and is logged at Error with the exception. The exception is marked (`Data["lari.logged"]`), so the run end and the
background dispatch do not log it a second time. A tool call rejected for arguments the model sent (`ArgumentException`) is
logged at Warning without a stack trace.

`RuntimeLimits.Default` and `new RuntimeLimits()` are the same limits, the documented defaults. A duration that is left out of
the constructor (or passed as `null`) keeps its default, so `new RuntimeLimits(MaxIterations: 3)` still has a 5 minute run, a 60
second tool call and a 5 minute stream idle timeout. No limit on a duration is always explicit: pass `TimeSpan.Zero`
(`new RuntimeLimits(MaxExecutionDuration: TimeSpan.Zero)`, or `Runtime:Limits:MaxExecutionDuration = 00:00:00`). A negative
value is refused with `ArgumentOutOfRangeException`, in the constructor and in a `with` expression too. Source:
`Lari/Lari.AI.Core/Runs/Domain/RuntimeLimits.cs`.

## Context window options

`AddLariAgentExecutionRuntime` also binds `RuntimeContextOptions` from `Runtime:Context` (`TryAdd`: a host that registers its own
`RuntimeContextOptions` keeps it). The model loop turns these into a per-call budget (`RuntimeContextBudget`) and passes the assembled
messages through [context compaction](execution-loop.md#context-compaction).

| Key | Default | Floor applied at run time | Effect |
| --- | --- | --- | --- |
| `Runtime:Context:MaxInputTokens` | 0 (from the model list) | 256 | Context window in tokens. 0 takes the context length the provider's model list reports for the model of the run; a positive value overrides it for every model (a per-model profile overrides both) |
| `Runtime:Context:UnknownModelContextTokens` | 32,000 | 256 | Window assumed when neither a setting nor the model list says how large it is (the OpenAI, Bedrock and Vertex lists report no context length) |
| `Runtime:Context:SummarizeHistory` | `true` | none | Replace the older part of a long conversation with a model-written summary, see [Long conversations](execution-loop.md#long-conversations) |
| `Runtime:Context:HistorySummaryTriggerRatio` | 0.80 | 0.1 to 1 | Fraction of the input budget at which the older part is summarized while the turn waits |
| `Runtime:Context:HistorySummaryBackgroundRatio` | 0.65 | 0 turns it off | Fraction of the input budget at which the older part is summarized without the turn waiting |
| `Runtime:Context:HistoryKeepRatio` | 0.30 | 0 to 0.9 | Fraction of the input budget the recent turns keep verbatim |
| `Runtime:Context:HistorySummaryTokens` | 2,000 | 64, at most a quarter of the input budget | Largest conversation summary |
| `Runtime:Context:SectionedSummaries` | false | none | Asks for the history summary in sections ordered by importance (goals and preferences, open items, facts and identifiers, decisions, work done, other). A summary over its size loses its least important sections instead of being rewritten; one that came back without sections is shortened as before |
| `Runtime:Context:UnifiedSummaries` | false | none | A `Summarized` compaction writes its summary with the instructions, data guard, time limit (`HistorySummaryTimeoutSeconds` instead of 10 seconds) and size handling of the history summary, including `SectionedSummaries`; `core.history-summary` then replaces its instructions and `core.compaction-summary` is not read |
| `Runtime:Context:AttachmentContextRatio` | 0.50 | 0 to 0.9 | Share of the input budget that uploaded files and long messages may fill for a run that cannot read files, see [long chat input](long-chat-input.md) |
| `Runtime:Context:MaxImagesPerRequest`, `Runtime:Context:MaxImageBytes` | 8, 5 MiB | none | Attached images sent to a vision model, see [chat image attachments](chat-image-attachments.md) |
| `Runtime:Context:HistorySummaryTimeoutSeconds` | 120 | none | Longest one summarizing call may take |
| `Runtime:Context:ReservedOutputTokens` | 0 (automatic: a tenth of the model's window, between 2,000 and 16,000) | 128 | Tokens kept free for the answer; the input budget is `MaxInputTokens` minus this. It no longer limits the answer: an agent's `MaxOutputTokens` is sent as it is (it is the operator's cap) and an agent without one sends no cap, so the model answers as long as it can; the reserve is also the output a budget hold counts for such an agent |
| `Runtime:Context:MaxHistoryTokens` | 0 (no cap) | 128 when set | Extra cap on replayed conversation history; without it the context window is the only limit |
| `Runtime:Context:MaxHistoryMessages` | 0 (no cap) | 1 when set | Extra cap on replayed history messages |
| `Runtime:Context:MaxSummaryTokens` | 1500 | 64 | Cap on a compaction summary |
| `Runtime:Context:MaxSummaryPasses` | 1 | 1 (at most 8) | Model calls one `Summarized` compaction may take. One call reads the newest 40,000 characters of what is dropped; more calls read the older history first and carry its summary forward. Each call is paid and has its own 10-second limit inside the run |
| `Runtime:Context:MaxToolResponseCharacters` | 16,000 | 256 | Cap on one tool result kept inline |
| `Runtime:Context:DefaultCharactersPerToken` | 4 | clamped to 1.5 to 8 | Heuristic token estimate when no `ITokenCounter` is registered |
| `Runtime:Context:CalibrateFromUsage` | `false` | true or false | Lowers each model's characters-per-token ratio from the input tokens the provider reports (counted with the model's real tokenizer); it never raises it above the configured one. In memory, per process |
| `Runtime:Context:CompactionTriggerRatio` | 0.85 | must be above 0 and at most 1 | Fraction of the input budget at which compaction starts; an out-of-range or non-numeric value fails registration |
| `Runtime:Context:CompactionTargetRatio` | 0.60 | at least 0.1 and below `CompactionTriggerRatio` | Fraction of the input budget a proactive compaction pass shrinks the transcript to (hysteresis, so the next rounds do not compact again); an invalid value fails registration with `Runtime:Context:CompactionTargetRatio must be a number greater than 0 and less than CompactionTriggerRatio.` A model profile that lowers only the trigger gets a target of 0.7 times it |
| `Runtime:Context:Strategy` | `Extractive` | none | `Extractive`, `Summarized`, `ServerCompaction` or `ClearToolUses` (case-insensitive; see [the execution loop](execution-loop.md#server-side-context)); anything else fails registration with `Runtime:Context:Strategy must be 'Extractive' or 'Summarized' or 'ServerCompaction' or 'ClearToolUses'.` |
| `Runtime:Context:SummarizationChatClientName` | unset | none | Chat client name used for summaries; required when `Strategy` is `Summarized` (globally or for the model), otherwise registration fails |
| `Runtime:Context:Models:{key}:{MaxInputTokens, ReservedOutputTokens, MaxHistoryTokens, MaxHistoryMessages, MaxSummaryTokens, MaxToolResponseCharacters, CharactersPerToken, CompactionTriggerRatio, CompactionTargetRatio, Strategy, SummarizationChatClientName}` | unset | as above | Per-model override (the compaction keys follow the same rules as the global ones); `{key}` is `provider/model`, the model id or the provider name, matched case-insensitively in that order |

Validation happens at registration, not at the first request. A code-built `RuntimeContextOptions` with `Summarized` and no client
name still falls back to the extractive strategy at run time. Source:
`Lari/Lari.AI.Runtime/Agents/Application/RuntimeContextOptions.cs` and `AgentExecutionRuntimeServiceExtensions.cs`.

## Diagnostics and observability

`LariDiagnostics` (`Lari.AI.Runtime` activity source and meter) emits the `AgentRun`, `AgentDelegation` and `ToolCall` activities and the `lari.agent.*`, `lari.tool.*`, `lari.budget.outcomes`, `lari.secrets.refused`, `rag.*` and `lari.cli.*` instruments. The spans are nested: `AgentDelegation` is a child of the parent run's span and the parent of the child run's `AgentRun`, and `ToolCall` spans are children of the run span, so a trace shows the delegation tree. `lari.budget.outcomes` counts budget decisions that touched a run, tagged only by `outcome` (`alert` when a budget crossed its alert threshold as the run started, `exceeded` when a budget stopped the run), so it has two series and never carries a tenant, user, agent or budget id. The instrument list, host subscription and cardinality guidance are in [Observability](../observability/index.md#runtime-instruments). Model and retrieval spans and token or error metrics are not emitted.

Provider error text never reaches `LariException.Message`. An adapter that parses a provider error body (the Anthropic adapter does, bounded to 16 KiB) puts sanitized values in `Exception.Data` under fixed keys instead (`anthropic.http_status`, `anthropic.request_id`, `anthropic.error_type`, `anthropic.error_code`, `anthropic.error_message`: control characters removed, 300 characters at most) and keeps the message to the status, the error type and the request id. Treat `Data["anthropic.error_message"]` as untrusted provider text: do not copy it into responses to end users or into logs at a level that is shipped to third parties.

## Security components

### `OutboundHttpPolicy`

A `SocketsHttpHandler` behind the clients of `OutboundHttpClients`, used by managed API
tools and `fetch_url_content` (see [Built-in Tools](built-in-tools.md#file-and-network-tools) and
[SSRF Protection](../security/index.md#ssrf-protection)):

- `AllowAutoRedirect = false` — prevents redirect-based SSRF bypass.
- `ConnectCallback` resolves the target host and rejects connections to loopback, RFC 1918 private, link-local (`169.254.169.254`), carrier-grade NAT, or IPv6 unique/site-local addresses.
- Validation occurs at socket connect time, not just DNS lookup, closing the DNS-rebind TOCTOU gap.

### `ApiToolHeaderMasking`

Masks sensitive header values (e.g., `Authorization: Bearer ...`) in admin
API responses. Retains a 4-character trailing hint for recognizability.
`ReconcileMaskedHeaders` preserves original secrets when editing a tool
without touching masked headers.

### `ZipBombGuard`

Inspects ZIP central directory before parsing `.docx` and `.xlsx` files. Rejects archives with:
- More than 5,000 entries
- Any single entry over 200 MB uncompressed
- More than 500 MB total uncompressed
- Compression ratio above 200:1

### Hooks authored through the admin API

Tenant administrators can set agent hooks over HTTP. `ExecuteTool` hooks add no execution right (the tool pipeline still authorizes, hides invisible tools and refuses tools that need approval). Command hooks (`BashCommand`, `Script`) run operator-owned shell text with the host process's rights, so they are refused unless the host registers a `HookCommandAllowlist` **and** names the tenant in `Runtime:Hooks:CommandHookTenants` (default empty); the executor checks the tenant again at run time. A command runs in a restricted process: a minimal environment without the host's variables, a new empty working folder, closed standard input, capped output and a share of the host's command slots per tenant ([how a command hook runs](hooks-and-placeholders.md#how-a-command-hook-runs)). Agent data, requests, responses, events and logs carry the command id only, never the command text. See [Authoring hooks through the admin API](hooks-and-placeholders.md#authoring-hooks-through-the-admin-api).

### Login attempt lockout

`PasswordAuthenticationService` enforces progressive lockout via `ILoginAttemptStore`:
- 5 failed attempts for a `(tenantId, identifier)` pair locks that identifier for 15 minutes.
- Successful login resets the counter.
- Lockout is per tenant+identifier (not global).

See [Security](../security/index.md) for the complete security documentation
(this page covers only the runtime-level components).

Each host sets deployment-specific SLO targets using its chosen tracing and metrics backend.

## See also

- [Execution Loop](execution-loop.md) — where `RuntimeLimits` are enforced
- [Security](../security/index.md) — the full security documentation
