← [Runtime](index.md) · [Documentation home](../README.md)

# Security & Diagnostics

## Runtime limits

Every run is governed by `RuntimeLimits`:

| Limit | Default | Description |
| --- | --- | --- |
| `MaxIterations` | 8 | Maximum model-call iterations per run |
| `MaxToolCalls` | 16 | Maximum tool invocations per run |
| `MaxDelegationDepth` | 3 | Maximum child-agent nesting depth |
| `MaxParallelToolCalls` | 4 | Maximum concurrent tool invocations |
| `MaxExecutionDuration` | 5 minutes | Total run deadline (linked `CancellationToken`) |
| `MaxIndividualToolDuration` | 60 seconds | Per-tool invocation deadline |
| `ModelStreamIdleTimeout` | 5 minutes | Longest a model stream may stay silent (no chunk, counting from the request) before the call fails; zero means no limit. See below |
| `MaxChildAgents` | 8 | Maximum number of child agents |
| `MaxAutoDelegationTargets` | 20 | Maximum delegation targets offered to an agent that delegates to all visible agents (`AutoDelegateToAllAgents`) |
| `MaxContextCompactionRetries` | 2 | Maximum retries when a provider rejects a prompt for exceeding its context window — see [Execution Loop](execution-loop.md#context-compaction) |
| `MaxActiveSkillsPerConversation` | 8 | Most catalog skills active at the same time in one chat session (a skill read with `read_skill` stays active for the conversation; above the limit `read_skill` refuses); 0 keeps a skill for the run that read it only. See [Skills stay active for the whole conversation](../skills/conversation-activation.md) |
| `MaxPausedTranscriptBytes` | 1048576 (1 MiB) | Largest serialized model transcript, in UTF-8 bytes, that a run without durable chat history (a delegated child or a run without a session) may store in its checkpoint when it pauses for an approval; a larger transcript ends the run `Failed` (`data.reason = paused_transcript_too_large`) instead of pausing it — see [Execution Loop](execution-loop.md#approval-flow). Must be positive |

The host binds these from the `Runtime:Limits` configuration section when it calls `AddLariAgentExecutionRuntime`; a key
that is absent keeps the default above, and `TimeSpan` limits are written as `hh:mm:ss` (for example
`Runtime:Limits:MaxExecutionDuration = 00:02:00`). Every limit key is the property name:
`MaxIterations`, `MaxToolCalls`, `MaxDelegationDepth`, `MaxParallelToolCalls`, `MaxExecutionDuration`,
`MaxIndividualToolDuration`, `ModelStreamIdleTimeout`, `MaxChildAgents`, `MaxAutoDelegationTargets`, `MaxContextCompactionRetries`, `MaxActiveSkillsPerConversation` and
`MaxPausedTranscriptBytes`. A negative value (and, for `MaxPausedTranscriptBytes`, zero) fails host start-up. A host that registers its own `RuntimeLimits` keeps it.

What a run ends as when it reaches a limit:

| Limit | State | Terminal event | `data.reason` |
| --- | --- | --- | --- |
| `MaxExecutionDuration` | `TimedOut` | `RunFailed` | `timed_out` |
| `MaxToolCalls` | `Failed` | `RunFailed` | `tool_call_limit` |
| `MaxIterations` | `Failed` | `RunFailed` | `iteration_limit` |

A run that reaches the tool-call limit or the iteration limit stops at once: there is no extra model turn without tools,
and the tool-call checkpoint is cleared. The iteration limit applies when the model still asks for tools after the last
allowed iteration; a model that answers in time completes normally.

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
| `Runtime:Context:MaxInputTokens` | 12,000 | 256 | Model context window assumed when a provider reports none |
| `Runtime:Context:ReservedOutputTokens` | 2,000 | 128 | Tokens kept free for the answer; the input budget is `MaxInputTokens` minus this |
| `Runtime:Context:MaxHistoryTokens` | 6,000 | 128 | Cap on replayed conversation history |
| `Runtime:Context:MaxHistoryMessages` | 50 | 1 | Cap on replayed history messages |
| `Runtime:Context:MaxSummaryTokens` | 600 | 64 | Cap on a compaction summary |
| `Runtime:Context:MaxToolResponseCharacters` | 16,000 | 256 | Cap on one tool result kept inline |
| `Runtime:Context:DefaultCharactersPerToken` | 4 | clamped to 1.5 to 8 | Heuristic token estimate when no `ITokenCounter` is registered |
| `Runtime:Context:CompactionTriggerRatio` | 0.85 | must be above 0 and at most 1 | Fraction of the input budget at which compaction starts; an out-of-range or non-numeric value fails registration |
| `Runtime:Context:CompactionTargetRatio` | 0.60 | at least 0.1 and below `CompactionTriggerRatio` | Fraction of the input budget a proactive compaction pass shrinks the transcript to (hysteresis, so the next rounds do not compact again); an invalid value fails registration with `Runtime:Context:CompactionTargetRatio must be a number greater than 0 and less than CompactionTriggerRatio.` A model profile that lowers only the trigger gets a target of 0.7 times it |
| `Runtime:Context:Strategy` | `Extractive` | none | `Extractive` or `Summarized` (case-insensitive); anything else fails registration with `Runtime:Context:Strategy must be 'Extractive' or 'Summarized'.` |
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

A `SocketsHttpHandler` applied to the shared `HttpClient` for managed API
tools and `fetch_url_content` (see [Built-in Tools](built-in-tools.md#file-and-network-tools)):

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

Tenant administrators can set agent hooks over HTTP. `ExecuteTool` hooks add no execution right (the tool pipeline still authorizes, hides invisible tools and refuses tools that need approval). Command hooks (`BashCommand`, `Script`) run operator-owned shell text with the host process's rights, so they are refused unless the host registers a `HookCommandAllowlist` **and** names the tenant in `Runtime:Hooks:CommandHookTenants` (default empty); the executor checks the tenant again at run time. Agent data, requests, responses, events and logs carry the command id only, never the command text. See [Authoring hooks through the admin API](hooks-and-placeholders.md#authoring-hooks-through-the-admin-api).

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
