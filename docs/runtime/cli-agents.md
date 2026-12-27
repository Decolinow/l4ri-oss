← [Runtime](index.md) · [Documentation home](../README.md)

# CLI agents: Claude Code, Codex and OpenCode

Operational guide for the community distribution: what the product provides, how to configure and run it, and what the tests cover. It takes precedence over the [design contract](anthropic-and-cli-agents.md), which keeps the design rationale, the compatibility criteria (sections 7 and 8) and a scope table.

## What is included

| Type (`executionKind`) | CLI | Providers qualified in this distribution |
| --- | --- | --- |
| `lari` | Lari's native model loop | Every registered chat provider, including `anthropic` (direct Messages API) |
| `claude-code` | `claude -p` | `anthropic` (qualified); `amazon-bedrock` and `vertex-ai` are configurable but not qualified (see [Provider of the Claude Code CLI](#provider-of-the-claude-code-cli)) |
| `codex` | `codex exec` | `openai`, `azure-openai` |
| `opencode` | `opencode run --standalone` | `anthropic`, `openai`, `openrouter`, `opencode`, `openai-compatible` |

All four types share the same chat, runs, history and trace. CLI execution is **disabled by default**: no backend is registered, and the API rejects CLI agents until the host enables it.

A CLI agent runs the CLI with its own model loop. It can call the read-only tools the agent declares through a loopback MCP bridge (see [Tool bridge](#tool-bridge-mcp)); the CLI's built-in shell, editor and web tools stay denied. Optional extensions (typed workspace operations, durable approvals, session resume and structured output) are described in [Extensions](#extensions). Without resume, the canonical history is sent again on every turn.

Not included: Bedrock and Vertex routes, hooks and triggers, binary artifacts and durable object storage for artifacts (see [Artifacts](#artifacts)).

## Enable

Call `builder.Services.AddLariCliAgentExecution(builder.Configuration)` (it reads `Runtime:CliAgents`; with `Enabled=false` or no section it registers nothing). Install each CLI at the version you qualified and give its **absolute** path. Keep keys in user secrets or environment variables, never in a checked-in `appsettings.json`.

```json
{
  "Runtime": {
    "CliAgents": {
      "Enabled": true,
      "WorkspaceRoot": "C:\\lari\\cli-workspaces",
      "TimeoutSeconds": 600,
      "MaxContextCharacters": 100000,
      "MaxConcurrentProcesses": 8,
      "ProcessQueueSeconds": 30,
      "Profiles": [
        {
          "Id": "codex-default",
          "TenantId": "default",
          "ExecutionKind": "codex",
          "Revision": "1",
          "Executable": "C:\\tools\\codex\\codex.exe",
          "Connections": [
            { "Id": "openai-main", "Provider": "openai", "Models": ["gpt-5"] }
          ]
        }
      ]
    }
  }
}
```

```bash
dotnet user-secrets set "Runtime:CliAgents:Profiles:0:Connections:0:ApiKey" "<key>"
```

The equivalent environment variable is `Runtime__CliAgents__Profiles__0__Connections__0__ApiKey`.

### Configuration reference

All keys live under `Runtime:CliAgents` (`CliAgentOptions.SectionName`, `Lari/Lari.AI.Runtime/Agents/Execution/Cli/CliAgentOptions.cs`). Environment variables replace `:` with `__`. `ApiKey` and `SessionEncryptionKey` are secrets; keep them in user secrets or a vault.

| Key | Default | Effect |
| --- | --- | --- |
| `Enabled` | `false` | Registers the CLI backend; with `false` or no section nothing is registered |
| `WorkspaceRoot` | a folder under the system temp path | Absolute root of the per-attempt directories (and of `sessions/` unless `SessionsRoot` is set); a relative path fails start-up |
| `SessionsRoot` | `<WorkspaceRoot>/sessions` | Absolute root of the resumable session directories and their sealed files. Replicas that resume a session on any pod point it at the shared workspace volume (the Helm chart does when `api.config.cliAgents.enabled` is set) while `WorkspaceRoot` stays per pod; a relative path fails start-up |
| `TimeoutSeconds` | `600` | Per-attempt limit; must be positive |
| `MaxContextCharacters` | `100000` | Cap on the prompt sent through stdin; must be positive |
| `MaxConcurrentProcesses` | `8` | Concurrent CLI processes per host |
| `ProcessQueueSeconds` | `30` | Wait for a free slot before a retryable refusal |
| `MaxApprovalPausesPerRun` | `5` | Times one run may pause for an approval before it fails with "too many approval pauses"; at least 1 (see [Durable approvals](#durable-approvals)) |
| `BudgetPolicy` | `Estimate` | `Estimate` or `RequireContainment` |
| `SessionEncryptionKey` | unset | Base64 256-bit key that seals resumable session directories |
| `Profiles:{n}:Id`, `TenantId`, `ExecutionKind`, `Revision` | `Revision` = `1` | Identity of the profile; `ExecutionKind` is `claude-code`, `codex` or `opencode` |
| `Profiles:{n}:Enabled` | `true` | A disabled profile is not checked or offered |
| `Profiles:{n}:Executable`, `MinimumVersion` | none | Absolute path of the native CLI and the minimum version it must report |
| `Profiles:{n}:BudgetContainment` | `None` | `Enforced` is an operator attestation; `Gateway` routes the attempt through the [metering gateway](#metering-gateway) and implies `CapFromBudget` |
| `Gateway:MaxRequestBytes`, `Gateway:MaxConcurrentUpstream` | `4194304`, `4` | Largest request body the metering gateway reads (at least 1024) and its concurrent upstream requests (at least 1) |
| `Profiles:{n}:MaxTokensPerAttempt`, `MaxBudgetUsd` | `0` (no cap) | Per-attempt token cap; dollar cap (Claude Code only) |
| `Profiles:{n}:CapFromBudget` | `false` | Lowers both caps to the remaining budget headroom (see [Budget and usage](#budget-and-usage)); valid for all three CLIs |
| `Profiles:{n}:OutputSchema` | unset | JSON Schema subset for structured output (not OpenCode) |
| `Profiles:{n}:Connections:{m}:Id`, `Provider`, `Revision`, `Enabled`, `Models` | `Revision` = `1`, `Enabled` = `true` | A provider connection; at least one model |
| `Profiles:{n}:Connections:{m}:ApiKey`, `BaseUrl`, `ApiVersion` | none | Credential, gateway URL, and Azure OpenAI API version |
| `Profiles:{n}:Connections:{m}:ClaudeCode:*` | see the section | Claude Code only: the provider-specific environment (`AwsRegion`, `VertexProjectId`, ...), model pins, prompt caching, thinking and output limits, `InheritEnvironment` and `TenantOverridable`; see [Provider of the Claude Code CLI](#provider-of-the-claude-code-cli) |
| `Profiles:{n}:Workspace:Enabled` | `false` | Typed workspace tools |
| `Profiles:{n}:Workspace:MaxFileBytes`, `MaxWrittenBytes`, `MaxListEntries` | `262144`, `1048576`, `1000` | Per-file, per-attempt write and listing limits; a listing that is cut says how many more entries exist |
| `Profiles:{n}:Workspace:CommandTimeoutSeconds`, `MaxCommandOutputBytes`, `ApprovalMinutes` | `30`, `262144`, `60` | Command limits and approval lifetime; output over the limit keeps its beginning and its end with a marker for the middle |
| `Profiles:{n}:Workspace:ApprovalRequired` | `write_file`, `run_command` | Operations that need an approval; configuration can only add to it |
| `Profiles:{n}:Workspace:Commands:{k}:Name`, `Executable`, `Arguments`, `ArgumentPattern`, `MaxExtraArguments`, `AllowOptions` | `MaxExtraArguments` = `4`, `AllowOptions` = `false` | Allowlisted commands |
| `Profiles:{n}:Resume:Enabled`, `TtlMinutes` | `false`, `60` | External session resume (Claude Code and Codex) |
| `Profiles:{n}:Delegation:Enabled`, `MaxDelegations` | `false`, `3` | `delegate_to_agent` bridge tool (Claude Code and Codex) |
| `Profiles:{n}:Attachments:Enabled`, `MaxFiles`, `MaxFileBytes`, `MaxTotalBytes`, `AllowedExtensions` | `false`, `5`, `1048576`, `5242880`, `.txt .md .json .csv .xml .yaml .yml .log` | Attached files (needs `Workspace.Enabled`) |
| `Profiles:{n}:Artifacts:Enabled`, `MaxFiles`, `MaxFileBytes`, `MaxTotalBytes`, `AllowedExtensions` | `false`, `10`, `1048576`, `5242880`, `.txt .md .json .csv .xml .yaml .yml .log` | Files collected from `artifacts/` after a successful attempt (needs `Workspace.Enabled`; a file above `Workspace.MaxFileBytes` cannot be written by the workspace tool in the first place; a configured extension list replaces the default) |

Startup validates the configuration and fails with an explicit message for a relative executable, a provider that is not qualified for the type, or a connection without models, or without a key (except a Claude Code connection to `amazon-bedrock` or `vertex-ai`, whose cloud settings are validated instead). On Windows an npm-installed CLI is usually a `.cmd` shim; a `.cmd` or `.bat` executable is rejected (`must be a native executable`) because `cmd.exe` mangles the quotes of the arguments the adapters pass (observed: an inline JSON argument arrived cut at its first space). Point the profile at the real binary the shim starts (the `.exe` under the package's `node_modules` folder; `where <name>` shows the shim, whose content names the target). Registration also fails when the `Executable` of an enabled profile, or of a workspace command of an enabled profile, does not exist (`... was not found`); a disabled profile is not checked.

At start the host also runs `<executable> --version` for each enabled profile (a minimal environment, no credential, 10 seconds), and logs `CLI profile <id> (<kind>) version <x.y.z>`. A profile can set `MinimumVersion` (for example `"2.1.259"`): the host then refuses to start when the installed CLI reports a lower version or none that can be read. `MinimumVersion` must parse as a version; leave it empty for no requirement. For Claude Code the documented floor is v2.1.259 (the `--permission-prompts` flag the adapter passes). That `--version` prints and exits for each of the three CLIs has not been confirmed against the installed binaries yet; confirm it in the qualification run before relying on `MinimumVersion`.

## How each execution runs

- At most `MaxConcurrentProcesses` (default 8) CLI processes run at the same time on a host. A further attempt waits up to `ProcessQueueSeconds` (default 30) for a slot and is then refused with a retryable rate-limit error ("Too many CLI attempts are running"); a parent that delegates holds its slot while its child waits for one, which is why the wait is bounded. The commands of `workspace_run_command` are not counted.
- One private directory per attempt (`workspace`, `home`, `tmp`) under `WorkspaceRoot`, removed at the end, including on failure or cancellation.
- Minimal environment: only the host's `PATH`/`SystemRoot`, a private `HOME`/`TEMP`, **the credential of the selected connection** and, for Claude Code, the documented provider variables of the connection's [`ClaudeCode` settings](#provider-of-the-claude-code-cli) (plus the host variables the operator listed in `InheritEnvironment`). The user's global credentials and configuration are not inherited.
- The prompt goes through stdin (canonical history plus the current message, capped by `MaxContextCharacters`). The adapter fixes the executable and arguments; no shell is involved.
- Timeout, cancellation and output limits terminate the whole process tree. A result is accepted only with a confirmed exit and exit code 0.
- No fallback: tenant, profile, connection and model are revalidated on every execution, and no other provider, model or credential is ever used.

## Budget and usage

- **Admission:** before any process starts, the runtime reserves the estimated input tokens (history plus message, about 4 characters per token) against the tenant, user and agent token budgets. If they do not fit, the execution ends with a `BudgetExceeded` event and no process is created. The reservation is released at the end of the attempt, including on failure or cancellation.
- **Measured usage:** usage is read from the CLI's own JSONL events (`result.usage` in Claude Code, `turn.completed.usage` in Codex, per-step `step_finish.tokens` in OpenCode), and each part is charged once: Codex's `input_tokens` includes the cache, so the cached read is separated before recording. Attempts that fail after reporting usage are still accounted. An attempt that is stopped before Claude Code prints its final `result` line (it paused for an approval, hit a cap, or was cancelled) is billed from what its stream already showed: the `message_start` input and cache figures and the `message_delta` output tokens of each model message, reported once as provisional usage; the final `result` figures replace them, so nothing is counted twice.
- **Usage on a resumed session:** Lari bills the `usage` each attempt reports. The Claude Code headless documentation says a resumed run reports the conversation's whole cost, and it does not say whether the token `usage` object is per run; whether Codex's `turn.completed.usage` restarts on `exec resume` is not documented either. `CliLiveEndToEndTests.ClaudeCodeResumedTurnReportsOnlyItsOwnUsage` and `CodexResumedTurnReportsOnlyItsOwnUsage` answer it (two plain turns, the second must not report more than 1.5 times the first) and need the real CLIs (`LARI_CLI_LIVE=1`); without a recorded run the answer is unknown and a resumed turn may be over-billed. Lari does not bill the difference, because no CLI has been shown to be cumulative.
- **Ledger:** usage becomes a `UsageRecorded` event and a ledger record whose `Executor` is the execution type (`claude-code`, `codex`, `opencode`), whose `ModuleName` is the provider of the route the attempt ran on (the execution type when there was no route) and whose `Model` is the model of that route (the agent's model when there was none). An attempt that reported no usage and ran no gateway call still writes a row, flagged `UsageUnavailable`; a gateway-metered attempt whose usage could not be read is flagged `IsEstimated`.
- **Per conversation:** with a session, `MaxTokensPerConversation` applies as in the model loop. A conversation already over the limit is refused before the process starts, and measured usage is added to the session total. If the sum exceeds the limit, the run ends with `BudgetExceeded` and fails without updating the session total; the ledger still records what was consumed.
- **Cost:** the runtime prices the attempt with the selected connection's provider and the model that ran, through the same provider catalogs and calculator as the model loop, charging cache reads and writes at their reported rates. The cost goes into the `UsageRecorded` event, the ledger and the session total. Without a known price for the provider/model pair the cost is unknown, never zero. Currency budgets are not reserved before execution (only tokens), so the cost enters the ledger at the end; a currency budget that is already exceeded refuses the run before the spawn, as for any run.
- **Containment:** Lari admits a CLI against an estimate and settles afterwards, so an attempt can exceed a budget (the CLI makes several model calls without returning control). `Runtime:CliAgents:BudgetPolicy` accepts `Estimate` (default, the behavior above) or `RequireContainment`. With `RequireContainment`, if any active limited budget (not `IsUnlimited`) applies to the tenant, user or agent, the run is refused before the spawn with `BudgetExceeded`, unless the profile is marked `BudgetContainment: Enforced` or `BudgetContainment: Gateway`. `Enforced` is an operator attestation Lari cannot verify: use it only when the provider key has its own spend limit or the route passes through a gateway that blocks at the cap. `Gateway` routes the attempt through Lari's own metering gateway (see [Metering gateway](#metering-gateway)), which Lari can verify, so it counts as contained. `MaxBudgetUsd` (Claude Code) and `MaxTokensPerAttempt` reduce the overshoot but do not replace that guarantee.
- **Per-attempt token cap:** the profile accepts `MaxTokensPerAttempt` (0 = no cap). As soon as the attempt's measured usage passes the cap, Lari cancels the process and the run ends with `BudgetExceeded` ("The attempt reached its token cap and was stopped."); usage already measured still goes to the ledger. The cap is only as fine as the usage the CLI reports: OpenCode reports every step (`step_finish`), so it stops right after the step that passed the cap; Claude Code and Codex report at the end of the turn, so the cap only interrupts them if usage appears earlier.
- **Cap from budget:** with `CapFromBudget: true` on the profile, the runtime reads the lowest remaining headroom among the active, limited token budgets that apply to the caller (the same applicability rule as the containment check) before the spawn, subtracts the tokens other running attempts of the tenant still hold, and uses `min(MaxTokensPerAttempt when above 0, headroom)` as the attempt's cap. The mechanism of the per-attempt token cap then applies: the process is cancelled once the reported usage passes it and the run ends `BudgetExceeded`, with the measured usage in the ledger. For Claude Code under a USD budget, `--max-budget-usd` becomes `min(MaxBudgetUsd when above 0, remaining USD budget)`; other currencies are not converted and keep the profile value. A headroom of zero or less (a budget exactly used up by running attempts) refuses the run before the spawn with `BudgetExceeded`. With no applicable limited budget nothing is derived and nothing new is refused. The overshoot is bounded by what the CLI reports: Claude Code and Codex report at the end of a turn and can still exceed the cap by one turn, OpenCode stops within one step. This is not a containment: a `CapFromBudget` profile still counts as uncontained under `RequireContainment` unless it is marked `BudgetContainment: Enforced` or `BudgetContainment: Gateway` (a gateway profile derives its allowance from the budget as if `CapFromBudget` were set). The attempt's allowance is itself a hold of the shared store (see the Guarantee of the gateway below); across replicas the headroom read does not see another replica's holds.
- **Metering gateway:** see [Metering gateway](#metering-gateway); it is the only route Lari itself can prove contained, with an overshoot of at most the model calls in flight.
- **Dollar cap (Claude Code):** the profile accepts `MaxBudgetUsd` (0 = no limit; rejected on other CLIs' profiles), passed through as `--max-budget-usd`. It is the CLI's own spend estimate, and the CLI stops when it passes the value; it is not a provider-enforced limit and does not replace `BudgetContainment: Enforced` or `Gateway`.
- **Known limits:** output the CLI has yet to generate is not part of the reservation, only what was measured. Containment through `BudgetContainment: Enforced` is attested by the operator, not proved by Lari; only `Gateway` is enforced by Lari itself, for token budgets and USD budgets (a budget in another currency is admitted for a gateway profile but not enforced by it).

### Metering gateway

`BudgetContainment: Gateway` on a profile starts an in-host metering gateway for every attempt, like the tool bridge: a listener on `127.0.0.1` with an ephemeral port, a random per-attempt token and bounded connections, disposed when the attempt ends (including failure, cancellation and a pause). Per-attempt provider keys are not part of this design (they need each provider's administrative key API); the gateway works through the `BaseUrl` the three CLIs already honor.

- **Substitution.** The CLI gets the gateway's loopback URL (`ANTHROPIC_BASE_URL`, `openai_base_url` or the Azure `base_url`, `provider.<id>.options.baseURL`) and the per-attempt token where it would get the key (`ANTHROPIC_API_KEY`, `CODEX_API_KEY`, `AZURE_OPENAI_API_KEY`, the OpenCode key variable). The real key and the configured upstream (the connection's `BaseUrl`, or the provider's default endpoint) never leave the host process: the gateway injects the real credential on the upstream request (`x-api-key` for Anthropic, `api-key` for Azure OpenAI, `Authorization: Bearer` otherwise). The gateway URL keeps the upstream's path, so the CLI builds the same request URLs.
- **What it forwards.** Anthropic: `POST /v1/messages` (OpenCode's Anthropic provider uses `/messages` under its `/v1` base) and `POST .../messages/count_tokens`. OpenAI, Azure OpenAI, OpenRouter, OpenCode Zen and generic compatible endpoints: `POST /responses`, `POST /chat/completions` and `GET /models`. Any other method or path is answered with `404`. The token is checked in constant time from the headers alone, before any body is read (`401` otherwise); a body over `Gateway:MaxRequestBytes` gets `413`; at most `Gateway:MaxConcurrentUpstream` upstream requests run at once and the others wait. Responses, including `text/event-stream` streams, are copied to the CLI as they arrive; upstream error statuses pass through unchanged and consume nothing.
- **Metering.** The attempt's allowance is its token cap (`MaxTokensPerAttempt` and the budget headroom; a gateway profile always derives the headroom as if `CapFromBudget` were set) minus the tokens already metered. Before forwarding a model call the gateway compares a conservative bound for it (the declared `max_tokens`, `max_output_tokens` or `max_completion_tokens`, or 4,096 when none is declared, plus the body length divided by four) with the allowance minus the bounds of the calls in flight. When it does not fit, the call is answered `429` with a provider-shaped error body, the process is stopped and the run ends `BudgetExceeded`; the usage metered so far is ledgered. After each response the usage fields are read (Anthropic `message_start` and `message_delta`, OpenAI `response.completed`, chat-completions `usage`, or the JSON body of a non-streamed response) and added to the attempt, so usage is metered per call instead of per turn. A successful response whose usage cannot be read is metered at its admission bound (fail closed) and a warning with the provider family only is logged; a chat-completions stream only carries usage when the CLI asks for it, so such a stream is metered at the bound otherwise. With a gateway the usage the CLI itself reports is ignored, so nothing is counted twice.
- **Guarantee.** The overshoot is bounded by the calls in flight when the allowance runs out, not zero: a call that was admitted is allowed to finish and may use more than its bound; the next call is refused. **Allowance hold.** The attempt's allowance is itself a hold of the shared budget store (`ReserveUpToAsync`): before the process is spawned the runtime holds `min(profile cap, budget headroom)` for the attempt (the amount granted, not the headroom that was read, becomes the attempt's cap), so an attempt on another replica sees the room already taken and is granted only what is left (or is refused when nothing is left); the hold lives for the attempt timeout plus two minutes and is released only after the attempt's usage is on the ledger (kept, extended, when the ledger row went to the outbox). **USD allowance.** With a USD budget the gateway enforces a dollar allowance like the token one: the runtime holds `min(MaxBudgetUsd when above 0, USD headroom)` (`ReserveUsdUpToAsync`), and the gateway admits a call only when `spent USD + USD in flight + bound` fits, with `bound = (declared output + input estimate) x price` (the dearest tier of the model's price), adds the real cost of each response from the usage it reported (a response whose usage cannot be read is booked at its bound), and refuses with the same `429` and stops the attempt. A model without a price under a USD allowance follows `Lari:Billing:UnpricedModelPolicy`: `Block` refuses the call, `Warn` (default) admits it and logs once. Not enforced by the gateway: currencies other than USD.
- **Providers.** Valid for `anthropic`, `openai`, `azure-openai`, `openai-compatible`, `openrouter` and `opencode`; a profile naming another provider fails start-up. Covered by tests against scripted loopback upstreams and a fake CLI that makes real HTTP calls through the gateway (`CliMeteringGatewayTests` and `CliGatewayIntegrationTests`). The tests do not use the real `claude`, `codex` and `opencode` binaries or a real provider: the usage field shapes, the real CLIs' use of the substituted URL and token, and the families' streaming behavior beyond the scripted endpoints must be confirmed once with a real key before a profile relies on them.

## Tool bridge (MCP)

A CLI agent can call the read-only tools the agent itself declares. For each attempt that has at least one eligible tool, the host starts an MCP server on `127.0.0.1` (ephemeral port) and removes it at the end of the attempt. With no eligible tool, no listener is created and the CLI's MCP configuration stays empty.

- **Authentication:** a random 256-bit token per attempt, compared in constant time and handed to the CLI only through the `LARI_BRIDGE_TOKEN` variable. It is never written to a file or to the arguments. The listener expires with the attempt timeout and accepts at most 4 parallel calls and 16 open connections (a further connection is closed at once; an idle connection frees its slot after 30 seconds). The token is checked from the request headers before any body is read, so a caller without it makes the host buffer nothing. When the attempt ends the listener stops accepting first, then waits up to 5 seconds for calls already running (so their result and the events they produce are not lost) before cancelling what is left.
- **Eligibility:** only tools declared on the agent, with `ReadOnly` risk and no required approval (neither by flag nor by `Destructive`/`Privileged` risk). The exposure policy and the user's authorization are re-evaluated on every call: a tool disabled mid-attempt is refused.
- **Execution:** the call takes the same path as the model loop (idempotency by ID, authorization, per-tool timeout, the run's `MaxToolCalls`). Denial, invalid arguments, a missing tool, a limit and a failure return to the CLI as a result with `isError`, without exposing internal detail.
- **Bounded results:** a result is bounded like a model-loop result (`RuntimeContextOptions.MaxToolResponseCharacters`, and over 200 lines it is replaced by a message that names the saved file), and the `ToolCallCompleted` event carries the same bounded text.
- **Events:** each call publishes a `ToolCallRequested` and a `ToolCallCompleted` on the run. They are emitted when the CLI produces its next output or at the end, so they arrive late if the CLI stays silent during the call.
- **Generated configuration:** Claude Code receives `mcpServers.lari` (type `http`, header with `${LARI_BRIDGE_TOKEN}`) and `--allowedTools mcp__lari`; Codex receives `[mcp_servers.lari]` with `bearer_token_env_var`; OpenCode receives a remote `mcp.lari` with `{env:LARI_BRIDGE_TOKEN}`.
- **Skills:** with `SkillBindings` on the agent, the bridge also offers `search_skills` and `read_skill`. A skill's instruction comes back as text through the tool itself (the textual projection), and `read_skill` records the activation on the run (and, in a chat session, on the conversation; the bridge lists the restored skills' tools too, without publishing `SkillRestored`). The skill's tools (honoring the binding override, which can only narrow) are then listed and callable, and remain subject to the same eligibility rules: a write tool or one that needs approval is never offered. Each read or search also publishes `SkillActivated` / `SkillSearchPerformed`. Limit: a CLI that lists tools only when it connects will not see the new ones; a call by name is already accepted, but the CLI only makes it if it knows the tool.
- **Not included:** MCP prompts and resources, and correlation with the CLIs' own `mcp_tool_call` items. The exact format of these configurations follows each CLI's documentation and must be confirmed on the versions you pin.

## Analytics and attribution

Budgets and the usage report are built from the usage ledger: every chat call, including a failed CLI attempt and a run without a session, has a row with its cost frozen on it, counted in the period and on the day of the call. The session aggregate is a read model for the session screens and for the per-conversation token limit; it is not an input of budgets or of the report.

The report has `ByExecution` (one row per executor, provider, model and agent, with records, tokens, cost, how many records have no price and how many reported no usage) and `Currencies` (currencies present in the cost; more than one means `TotalCost` adds different units). The executor is the execution kind (`lari` for the native loop, `claude-code`, `codex`, `opencode`) and the provider is that of the priced model (the route provider for a CLI attempt). A chat that switches agent or route appears under each. A summed `Cost` with `UnpricedRecords` above zero is a lower bound.

A budget counts a call as soon as its ledger row is written (a check can lag by the five-second usage cache, never by the background update of the session aggregate).

## API

- `GET /api/admin/agent-execution-options`: profiles and connections enabled for the tenant (IDs and models only; no keys or paths). Empty when the feature is disabled. The same connections are also served, flattened one entry per enabled connection, by `GET /api/admin/agent-providers?executionKind=<claude-code|codex|opencode>` (optionally with `executionProfileId`), which marks the response with `X-Lari-Catalog-Version: 2`; see the [API reference](../api/index.md#get-apiadminagent-providers).
- `POST`/`PUT /api/admin/agents` accept `executionKind`, `executionProfileId`, `providerConnectionId` and `modelId`. A missing `executionKind` means `lari` on create and keeps the current type on update. Invalid combinations return 400.
- In the agent editor, the **Execution type** selector only appears when at least one profile exists; profile, connection and model must be chosen explicitly.
- `GET /api/lari/cli-approvals` and its decision routes are described under [durable approvals](#durable-approvals) and in the [API reference](../api/index.md#cli-agent-approvals-apilaricli-approvals).

## Operation and observability

### Recovery and cleanup

- Each attempt uses `<WorkspaceRoot>/<32 hex>`; the directory is deleted in a `finally`. If the host process dies before that, the `CliWorkspaceJanitor` (a hosted service, active only with `Enabled=true`) sweeps the root every 15 minutes and removes attempt directories older than `TimeoutSeconds + 5 min`. Directories with any other name are never touched. The janitor also removes expired external sessions, and sweeps `SessionsRoot` (default `WorkspaceRoot/sessions`) for orphans (a session directory, or `<id>.sealed` file, that no record owns any more, for example after a restart with the in-memory session store): an entry named by 32 hex characters that has not been written for `max(60 minutes, the largest Resume.TtlMinutes) + TimeoutSeconds + 5 minutes` is deleted. The store has no list operation, so only age decides; an active plaintext session directory is touched at the start of every attempt, and entries with any other name are never touched.
- Cancellation or a lost lease after measurement: usage already measured is settled exactly once (event and ledger), the reservation is released, and the run ends with a single terminal event (`RunCancelled`).
- A worker without the type's backend fails the run before any spawn ("backend is not available"). A profile or connection disabled between queueing and execution also fails before the spawn, because the catalog is resolved on every attempt.

### Metrics

Meter `Lari.AI.Runtime`. Labels are limited to `kind` (`claude-code`, `codex`, `opencode`) and a fixed outcome; run ids, tenants, users, prompts and outputs never become labels.

| Instrument | Labels | Meaning |
|---|---|---|
| `lari.cli.attempts` | `kind`, `outcome` (`completed`, `failed`, `cancelled`, `refused`, `budget_exceeded`, `timed_out`, `paused`) | attempts by outcome; `paused` = the attempt ended for an approval and the run waits (or for a delegated child that waits); `refused` = stopped at budget admission; `timed_out` = the attempt ran past `TimeoutSeconds` (the run ends `TimedOut` with a `RunFailed` event whose reason is `timed_out`) |
| `lari.cli.attempt_duration` (s) | `kind` | attempt duration |
| `lari.cli.first_text` (s) | `kind` | time to first text |
| `lari.cli.resume` | `kind`, `outcome` (`started`, `resumed`, `refused`, `busy`) | attempts of a resumable profile: `started` = first turn or a new session, `resumed` = the CLI continued its own session, `refused` = an existing session was not usable (edited history, other route, expired, missing or tampered directory) and the history was replayed, `busy` = another attempt held the session and nothing was persisted. A rising `refused` share is the signal that resume is not working |
| `lari.cli.bridge_calls` | `outcome` (`ok`, `error`) | tool calls the CLI made through the MCP bridge |
| `lari.cli.gateway_requests` | `kind`, `outcome` (`forwarded`, `refused_budget`, `refused_auth`, `refused_request` for an unknown path or an oversized body, `upstream_error`) | requests the metering gateway handled |

Stdout is never logged. A damaged stdout line that starts like JSON is skipped and counted: when any were skipped, one warning (`CLI stream skipped malformed lines`, with the kind and the count, never the line) is logged, also when the attempt then fails with `malformed_output`. On a failed attempt the last 2,000 characters of stderr are logged at warning level (`CLI stderr tail`, with the kind only) after the secrets of the attempt's environment, bearer tokens and `sk-` keys are removed and control characters are replaced; the tail never goes into a run event or to the user. Failure messages shown to the user are generic, and process content is not persisted.

### Guide by type

Common prerequisites: the CLI installed and pinned by absolute path, `Runtime:CliAgents:Enabled=true`, a profile/connection/model authorized for the tenant, and the provider key in user secrets or an environment variable.

| Type | Provider | Minimum configuration | Diagnosis | Rollback |
|---|---|---|---|---|
| `claude-code` | `anthropic`; `amazon-bedrock`, `vertex-ai` (configurable, not qualified) | profile with the `claude` `Executable` and a connection of that provider | run fails early → check profile/model in the catalog; `refused` in `lari.cli.attempts` → budget | `Enabled=false` or disable the profile |
| `codex` | `openai`, `azure-openai` | profile with the `codex` `Executable`, `openai` or `azure-openai` connection | same; sandbox flags vary by version | same |
| `opencode` | `anthropic`, `openai`, `openrouter`, `opencode`, `openai-compatible` | profile with the `opencode` `Executable` | same; generated config in a per-attempt `opencode.json` | same |

### Qualification status

| Item | Coverage |
|---|---|
| Event parsing, usage, MCP bridge, budget, cleanup, metrics, workspace operations, approvals, sessions, structured output, attachments, citations, delegation | Automated tests with a fake process, scripted backends and fixtures |
| Generated configuration accepted by the real CLIs and bridge reachable (`CliLiveCompatibilityTests`, deliberately invalid key) | Opt-in test with the installed CLIs (`LARI_CLI_LIVE=1`); the CLI versions pinned in the Docker image are the ones it targets |
| End-to-end execution with the real CLIs and a scripted model (`CliLiveEndToEndTests`): bridge call, text, usage, Azure-style Codex, OpenCode custom provider, token cap, Codex structured output, Claude Code and Codex session resume | Opt-in test with the installed CLIs |
| OpenCode with a free OpenCode Zen model (provider `opencode`; variables `LARI_OPENCODE_ZEN_KEY`, `LARI_OPENCODE_ZEN_MODEL`) | Opt-in test |
| Process-supervisor tests (output, stdin, timeout, process-tree kill) with a fake CLI that is a PowerShell script on Windows and `/bin/sh` on Linux (`FakeCli`) | Automated tests on Windows and Linux |
| Durable approval and session stores against real MongoDB and PostgreSQL | Shared contract suite |
| Live on the local stack with Claude Code on Haiku through the Anthropic provider module key (`cli` suite): registration, stream and cost, approvals with resume, cancel and budget, skills, read-only tools, an MCP tool, citations, delegation, artifacts, session resume | The `cli` suite of the [validation harness](../operations/real-world-validation.md#cli-agents-claude-code-on-haiku) (a tiny cost per run) |
| Execution with a paid provider key (three turns, reload, cancellation), the real Anthropic API (streaming, cache, thinking), a real Azure OpenAI resource | Operator qualification |
| Claude Code against Amazon Bedrock or Google Vertex AI with a real account (generated environment, validation, tenant layer and scrubbing are covered by automated tests) | Operator qualification |
| Hooks and triggers | Not supported |

Record the exact CLI version when you qualify a profile; the acceptance journey is three turns with reload and cancellation, plus a tool call and a skill.

## Docker image with the CLIs

`Lari/Lari.AI.Api/Dockerfile.cli-agents` builds the API with Node and the three CLIs at pinned versions (build args `CLAUDE_CODE_VERSION`, `CODEX_VERSION`, `OPENCODE_VERSION`; defaults 2.1.325, 0.169.0 and 2.3.0), installed under `/opt/cli-agents`. Profiles must point to `/opt/cli-agents/bin/claude`, `/opt/cli-agents/bin/codex` and `/opt/cli-agents/bin/opencode`. Set each profile's `MinimumVersion` to the pinned version of its build arg, so an image built with another version fails at start instead of at the first run.

```bash
docker build -f Lari/Lari.AI.Api/Dockerfile.cli-agents -t lari-api-cli-agents:local .
```

`Lari/Lari.AI.Api/compose.cli-agents.yaml` is an overlay of `compose.yaml` (read-only root filesystem, `cap_drop: ALL`, `no-new-privileges`) that enables the Claude Code profile and mounts the per-attempt workspaces on an executable tmpfs (`/var/lib/lari/cli-workspaces`), because the CLIs unpack helper binaries into the private home. It requires `LARI_CLI_TENANT`, and for the default `anthropic` provider `ANTHROPIC_API_KEY` or `LARI_CLI_API_KEY` (the host refuses to start without a key; the provider and its cloud settings are described under [Provider of the Claude Code CLI](#provider-of-the-claude-code-cli)). Three optional variables tune it: `LARI_CLI_BUDGET_POLICY` (default `Estimate`, the profile's `BudgetPolicy`), `LARI_CLAUDE_MODEL` (the model allowed for the profile, default `claude-sonnet-5-5`) and `LARI_APP_UID` (the uid and gid that own the workspace tmpfs, default `1654`, the image's non-root user):

```bash
docker compose -f Lari/Lari.AI.Api/compose.yaml -f Lari/Lari.AI.Api/compose.cli-agents.yaml up --build
```

Codex and OpenCode profiles follow the same `Runtime__CliAgents__Profiles__N__*` pattern.

### Local stack with the CLI

`scripts/local-stack.sh update --cli-agents` runs the API from this image (`compose.cli-agents.yaml` is added to the stack's compose files) with a Claude Code profile for the tenant `LARI_CLI_TENANT` (default `default`) and the model `LARI_CLAUDE_MODEL` (default `claude-haiku-5-5`, the cheapest). `--cli-workspace` also turns on the typed workspace tools and attachments of the profile (`LARI_CLI_WORKSPACE_ENABLED` of the overlay, which also turns on session resume, delegation and artifacts), which a CLI agent needs to read an attached file or to ask for an approval; `--no-cli-agents` brings the standard image back. The switches are recorded in the state file (`LARI_CLI_AGENTS`, `LARI_CLI_AGENTS_WORKSPACE`, appended when missing, so an existing state file stays valid); the data volumes are not touched.

How the key reaches the CLI, so you can judge the exposure:

- The key is **the one configured in the Anthropic provider module** (Admin > Modules > Anthropic > API Key of the tenant, or `Modules__anthropic__ApiKey` of the host): the profile's connection is `ApiKey: provider:anthropic`, read when each attempt starts. The stack needs no key in the shell, and nothing about the key is in the compose file, the state file or the container's environment. Configure the module first; a CLI run before that fails with `The anthropic provider module has no ApiKey configured for this tenant`.
- Explicit override: with `ANTHROPIC_API_KEY` or `LARI_CLI_API_KEY` in the shell of the `scripts/local-stack.sh` command the connection carries that key instead (it then is in the API container's environment, visible to anyone who can run `docker inspect`, and the script never records it).
- Per attempt the key is in the CLI process's environment (`ANTHROPIC_API_KEY`); it is never in an argument, a generated file, a run event, a trace or the answer, and the stderr tail of a failed attempt is scrubbed before it is logged.
- The tenant is `LARI_CLI_TENANT` (default `default`): the module key read is the one of the tenant that runs the agent.

The `cli` suite of the [real-world validation harness](../operations/real-world-validation.md#cli-agents-claude-code-on-haiku) is the end-to-end proof against this stack. The image build installs Node and npm packages: it needs network access and a few minutes and is not run by the repository's tests.

### Kubernetes (Helm)

The chart already accepts `api.extraEnv` and `api.extraVolumes`; use the `Dockerfile.cli-agents` image in `api.image.repository` and mount the workspaces on an `emptyDir` (executable, because the chart's `securityContext` keeps the root filesystem read-only):

```yaml
api:
  image: { repository: registry.example/lari-api-cli-agents, tag: "<immutable build>" }
  extraEnv:
    - { name: Runtime__CliAgents__Enabled, value: "true" }
    - { name: Runtime__CliAgents__WorkspaceRoot, value: /var/lib/lari/cli-workspaces }
    - { name: Runtime__CliAgents__Profiles__0__Id, value: claude-code }
    - { name: Runtime__CliAgents__Profiles__0__TenantId, value: my-tenant }
    - { name: Runtime__CliAgents__Profiles__0__ExecutionKind, value: claude-code }
    - { name: Runtime__CliAgents__Profiles__0__Executable, value: /opt/cli-agents/bin/claude }
    - { name: Runtime__CliAgents__Profiles__0__Connections__0__Id, value: anthropic }
    - { name: Runtime__CliAgents__Profiles__0__Connections__0__Provider, value: anthropic }
    - { name: Runtime__CliAgents__Profiles__0__Connections__0__Models__0, value: claude-sonnet-5-5 }
    - name: Runtime__CliAgents__Profiles__0__Connections__0__ApiKey
      valueFrom: { secretKeyRef: { name: lari-cli-keys, key: anthropic } }
  extraVolumes:
    - { name: cli-workspaces, emptyDir: { sizeLimit: 512Mi } }
  extraVolumeMounts:
    - { name: cli-workspaces, mountPath: /var/lib/lari/cli-workspaces }
```

The snippet follows the chart's existing keys.

### Diagnosing failures

The error shown to the user is generic by design. The host log has `CLI attempt failed` with the CLI kind and a **code** from an allowlist (never CLI or model text): `authentication_error` and `api_error` (Claude Code), `http_401`/`http_429` and `turn_failed` (Codex), `provider.auth`, `provider.free-limit` and `provider.transport` (OpenCode), `exit_<n>` when the process exited without a failure event, `finish_<reason>` when OpenCode's last step ended for a reason other than `stop` (for example `finish_length`; the reason is OpenCode's own string, restricted to the same allowlist of characters), or `malformed_output` when more than 20 stdout lines that start like JSON could not be parsed (one damaged line is skipped). Codes outside the allowlist become `unknown`.

### Compatibility test with the installed CLIs

`CliLiveCompatibilityTests` runs the real backend against the installed CLIs with a deliberately invalid key. It proves that the generated arguments and configuration are accepted and that the CLI reaches the MCP bridge, without calling a model. It is skipped unless the variables are set:

```bash
LARI_CLI_LIVE=1 LARI_CLI_CLAUDE=$(which claude) LARI_CLI_CODEX=$(which codex) LARI_CLI_OPENCODE=$(which opencode) \
  ./bin/Debug/net10.0/Lari.AI.Runtime.Tests --filter-class "*CliLiveCompatibilityTests"
```

The image runs the CLIs as an unprivileged user (`uid 1654`) with a read-only root filesystem, `cap_drop: ALL`, `no-new-privileges` and a tmpfs for the workspaces. The CLI environments also turn off telemetry and update checks.

### Recorded streams per CLI version

`CliRecordedFixtureTests` replays every `*.jsonl` under `Lari/Lari.AI.Runtime.Tests/Agents/Execution/Domain/Fixtures/<kind>/<cli version>/` through `CliExecutionRunner` (a fake CLI prints the file, on Windows and Linux) and compares the result with the sibling `<name>.expected.json` (`output`, `sessionIdPresent`, `inputTokens`, `outputTokens`, `errorCode`). The kind folder is `claude-code`, `codex` or `opencode`. A change in a CLI's event stream shows up as a failing replay.

The folders that exist today are named `synthetic`: they were written by hand from the event shapes the parser already documents (plain answer, bridged tool call, invalid key, per CLI), not recorded, because recording needs the installed CLIs. Replace them with real recordings: with `LARI_CLI_LIVE=1`, the scripted endpoints of `CliLiveEndToEndTests` and the CLI's own `--version` as the folder name, capture stdout of each scenario through `CliProcessSupervisor`, scrub it (session, thread, request, organization and account identifiers become placeholders of the same shape, absolute paths become `/workspace`; search the files for `sk-`, `Bearer`, `@` and the home directory name), write the expectation next to it and delete the `synthetic` folder of that CLI. To add a version after an upgrade, add a new version folder next to the old one and keep both: the old stream is the regression test for the old format. Never record against a real account.

### End-to-end test with a scripted model

For a run you can start without installing a CLI, see the [CLI agent workspace example](../examples/cli-workspace.md): it drives the approval pause and resume and the metering gateway with a fake CLI executable and a scripted upstream, and states what that does not prove.

`CliLiveEndToEndTests` runs complete attempts with the real CLIs against a scripted model endpoint (configured through the connection's `BaseUrl`): the model asks for the MCP bridge tool and then answers with its result. For the three CLIs it covers parsing of the real stream, the tool call through the gateway, the streamed text and the measured usage. It uses no provider account or key. Same variables as the compatibility test.

Generated configuration notes:

- **Codex:** the bridge server uses `default_tools_approval_mode = "approve"` because Codex refuses MCP calls that need approval under `approval_policy = "never"`. The configuration turns off the shell, web, apps, plugins and sub-agents and clears the environment inherited by commands. `error` events such as `Reconnecting... n/5` are not failures if the attempt recovers, and non-JSON stdout lines are ignored.
- **OpenCode 2.x:** `mcp.servers`, `oauth: false` and a `permissions` list; every action is denied and only `lari_*` (plus reading `AGENTS.md`) is allowed. The package is `@opencode/cli`; the 1.x `opencode-ai` line has no `--standalone`. Denying the `read` action makes OpenCode Zen answer every request with a bogus `provider.free-limit` (429).
- **Claude Code:** starts with no built-in tools (`--tools ""`).

Usage: Codex reports the turn's accumulated usage (all model requests summed).

### Per-connection `BaseUrl`

`Runtime:CliAgents:Profiles:N:Connections:M:BaseUrl` points the connection at a gateway or proxy (an absolute http/https URL): `ANTHROPIC_BASE_URL` in Claude Code, `openai_base_url` in Codex and `provider.<id>.options.baseURL` in OpenCode. It is also the way to put a gateway with a spend cap in front of the CLI and attest `BudgetContainment: Enforced`. With `BudgetContainment: Gateway` the CLI instead receives the address of Lari's [metering gateway](#metering-gateway), which forwards to this `BaseUrl` (or the provider's default endpoint when it is unset).

### Azure OpenAI in Codex

A connection with `Provider: "azure-openai"` (Codex only) generates `model_provider = "azure"` and a `[model_providers.azure]` with `base_url` (the connection's `BaseUrl`, required, pointing to the resource's `/openai`), `wire_api = "responses"`, `query_params = { api-version = ... }` (`ApiVersion`, default `2025-04-01-preview`) and the key sent both as `Authorization: Bearer` and as an `api-key` header, from `AZURE_OPENAI_API_KEY`. The agent's model is the deployment name. Verified against the real Codex and a scripted Responses endpoint (`api-version` and `api-key` arrive on every call); not tested against a real Azure resource. Without a registered price for `azure-openai`, the cost is unknown.

### OpenAI-compatible gateway in OpenCode

A connection with `Provider: "openai-compatible"` (OpenCode only; `BaseUrl` required) declares a custom provider `custom` with the `@ai-sdk/openai-compatible` package (already bundled in OpenCode 2.3.0, no runtime install), the connection's `baseURL` and the selected model. It is the path for gateways that only speak chat completions (LiteLLM, vLLM, internal proxies). The key does not go into the file: `opencode.json` uses `{env:LARI_PROVIDER_API_KEY}` and the variable exists only in the process environment. Verified with the real OpenCode against a scripted `/chat/completions` endpoint (bridge tool call, streamed text, measured usage and `Authorization: Bearer`). Without a registered price for `openai-compatible`, the cost is unknown.

### Provider of the Claude Code CLI

A Claude Code connection chooses where the CLI sends its model calls with its `Provider`: `anthropic` (the Anthropic API, or a gateway when the connection has a `BaseUrl`), `amazon-bedrock` or `vertex-ai`. The CLI is configured only through the environment variables it documents ([Amazon Bedrock](https://code.claude.com/docs/en/amazon-bedrock), [Google Vertex AI](https://code.claude.com/docs/en/google-vertex-ai), [environment variables](https://code.claude.com/docs/en/env-vars)); Lari builds them per attempt from the typed `ClaudeCode` settings of the connection (`CliClaudeCodeSettings`, `ClaudeCodeEnvironment`). The provider is also the route used for pricing (`amazon-bedrock` and `vertex-ai` are the names of the price providers), so the cost of an attempt is the usage the CLI reports priced against the model id of the connection; an application inference profile ARN has no price and its cost is unknown, never zero, and the whole attempt is priced at the agent's model even when the CLI also called another one (`HaikuModel`, `SubagentModel`). Whether the Vertex AI price list covers a Claude model id was not checked.

The tests check the generated environment, the validation and the scrubbing, not the CLI's behaviour against the cloud; qualify the route with your own Bedrock account or Vertex project.

| Provider | Variables Lari sets (from) |
| --- | --- |
| `anthropic` | `ANTHROPIC_API_KEY` (`ApiKey`) or, with `CredentialScheme: BearerToken`, `ANTHROPIC_AUTH_TOKEN`; `ANTHROPIC_BASE_URL` (`BaseUrl`, or the metering gateway's address) |
| `amazon-bedrock` | `CLAUDE_CODE_USE_BEDROCK=1`; `AWS_REGION` (`AwsRegion`, required); `AWS_PROFILE`, `AWS_SHARED_CREDENTIALS_FILE`, `AWS_CONFIG_FILE` (`AwsProfile`, `AwsSharedCredentialsFile`, `AwsConfigFile`); `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`, `AWS_SESSION_TOKEN` (`AccessKeyId`, `SecretAccessKey`, `SessionToken`); `AWS_BEARER_TOKEN_BEDROCK` (`ApiKey`, a Bedrock API key); `ANTHROPIC_BEDROCK_BASE_URL` (`BaseUrl`); `CLAUDE_CODE_SKIP_BEDROCK_AUTH=1` (`SkipCloudAuth`); `ANTHROPIC_BEDROCK_REGION_PREFIX`, `ANTHROPIC_BEDROCK_SERVICE_TIER`, `ANTHROPIC_SMALL_FAST_MODEL_AWS_REGION` (`BedrockRegionPrefix`, `BedrockServiceTier`, `SmallFastModelRegion`) |
| `vertex-ai` | `CLAUDE_CODE_USE_VERTEX=1`; `ANTHROPIC_VERTEX_PROJECT_ID` (`VertexProjectId`, required); `CLOUD_ML_REGION` (`VertexRegion`, required); `VERTEX_REGION_CLAUDE_*` (`VertexRegionOverrides`, keys such as `HAIKU_4_5`); `GOOGLE_APPLICATION_CREDENTIALS` (`GoogleApplicationCredentials`); `ANTHROPIC_VERTEX_BASE_URL` (`BaseUrl`); `CLAUDE_CODE_SKIP_VERTEX_AUTH=1` (`SkipCloudAuth`) |
| all | `ANTHROPIC_DEFAULT_OPUS_MODEL`, `ANTHROPIC_DEFAULT_SONNET_MODEL`, `ANTHROPIC_DEFAULT_HAIKU_MODEL`, `CLAUDE_CODE_SUBAGENT_MODEL` (`OpusModel`, `SonnetModel`, `HaikuModel`, `SubagentModel`); `DISABLE_PROMPT_CACHING`, `DISABLE_PROMPT_CACHING_HAIKU`, `DISABLE_PROMPT_CACHING_SONNET`, `DISABLE_PROMPT_CACHING_OPUS` (the matching `DisablePromptCaching*`, emitted as `1` only when true); `CLAUDE_CODE_PROMPT_CACHE_TTL` and `CLAUDE_CODE_SUBAGENT_PROMPT_CACHE_TTL` (both from `PromptCacheTtl`: the main conversation and the subagent, workflow and background requests); `MAX_THINKING_TOKENS`, `CLAUDE_CODE_EFFORT_LEVEL`, `CLAUDE_CODE_DISABLE_ADAPTIVE_THINKING`, `CLAUDE_CODE_MAX_OUTPUT_TOKENS` (`MaxThinkingTokens`, `EffortLevel`, `DisableAdaptiveThinking`, `MaxOutputTokens`); `ANTHROPIC_CUSTOM_HEADERS` (`SecretCustomHeaders`, a secret) |

The model the agent selects is always passed as `--model`, which wins over `ANTHROPIC_MODEL`; it must be one of the connection's `Models` and has to be an id of the selected provider (for Bedrock `us.anthropic.claude-sonnet-4-6`, `anthropic.claude-sonnet-5` or an inference profile ARN; for Vertex AI `claude-sonnet-4-6` or `claude-haiku-4-5@20251001`). The CLI checks the model pins and falls back to another model itself; Lari sets none of that.

**Validation at start.** The host refuses to start for: Bedrock without `AwsRegion`, or a region or Vertex location the CLI would silently treat as unset (the CLI then uses `us-east-1` or `us-east5`); Vertex without `VertexProjectId` or `VertexRegion`, or an unknown `VertexRegionOverrides` key; settings of another provider on the connection (Bedrock and Vertex cannot be combined); a Bedrock `ApiKey` together with AWS access keys or a profile (the CLI would ignore the others); `AwsProfile` without `AwsSharedCredentialsFile` or `AwsConfigFile`; an access key without its secret; `SkipCloudAuth` without a `BaseUrl`; a Vertex connection with an `ApiKey`; `BudgetContainment: Gateway` with Bedrock or Vertex; an unknown `InheritEnvironment` or `TenantOverridable` name; `MaxThinkingTokens` between 1 and 1023, an unknown effort or cache TTL, and a secret shorter than 8 characters (too short to be removed from diagnostics). A model id that does not look like the provider's format (a Bedrock connection with `claude-sonnet-5-5`, a Vertex one with `us.anthropic...`) and a missing credential source only produce a warning in the host log at start.

**Credentials of the host.** The attempt's environment is minimal and its home is private, so `~/.aws`, `~/.config/gcloud` and the host's own cloud variables are not visible. Give the credential explicitly (a Bedrock API key in `ApiKey`, AWS keys, or a Vertex key file path) or name the host variables to pass through in `InheritEnvironment`, chosen from a fixed list per provider: Bedrock `AWS_ROLE_ARN`, `AWS_WEB_IDENTITY_TOKEN_FILE`, `AWS_ROLE_SESSION_NAME`, `AWS_CONTAINER_CREDENTIALS_RELATIVE_URI`, `AWS_CONTAINER_CREDENTIALS_FULL_URI`, `AWS_CONTAINER_AUTHORIZATION_TOKEN_FILE`, `AWS_EC2_METADATA_DISABLED`, `AWS_STS_REGIONAL_ENDPOINTS`, `AWS_DEFAULT_REGION`; Vertex `GOOGLE_APPLICATION_CREDENTIALS`, `GOOGLE_CLOUD_PROJECT`, `GCLOUD_PROJECT`, `GCE_METADATA_HOST`, `GCE_METADATA_IP`; every provider `HTTPS_PROXY`, `HTTP_PROXY`, `NO_PROXY`, `NODE_EXTRA_CA_CERTS`, `SSL_CERT_FILE`. A listed name the host does not have is skipped. When `HTTP_PROXY` or `HTTPS_PROXY` is passed, `NO_PROXY` also always lists `127.0.0.1`, `localhost` and `::1`, so the loopback tool bridge and metering gateway (which receive a per-attempt token) are never sent through the proxy. A file a variable points to (a web identity token, a key file) must be readable by the host user and is readable by the CLI.

**Tenants.** A tenant cannot change the provider, a credential, a region, a project or an endpoint. The operator opens settings one by one in `TenantOverridable`, from `OpusModel`, `SonnetModel`, `HaikuModel`, `SubagentModel`, `DisablePromptCaching`, `DisablePromptCachingHaiku`, `DisablePromptCachingSonnet`, `DisablePromptCachingOpus`, `PromptCacheTtl`, `MaxThinkingTokens`, `EffortLevel`, `DisableAdaptiveThinking` and `MaxOutputTokens` (empty by default, so nothing). A tenant sets an opened setting in the **Claude Code CLI environment** module (`claude-code`) of the administration console; its fields are typed (switches, enums, numbers with a range) and the provider is shown read only and informational (the host chooses it on each connection; a gateway is the `anthropic` provider with a `BaseUrl`, there is no fourth choice), with the host's provider as its value when all Claude Code connections use the same one. A model must be one of the connection's models, and `MaxThinkingTokens` and `MaxOutputTokens` cannot exceed the host's own value when it sets one. An agent's reasoning effort and output limit also reach `CLAUDE_CODE_EFFORT_LEVEL` and `CLAUDE_CODE_MAX_OUTPUT_TOKENS`, only when the host opened `EffortLevel` or `MaxOutputTokens`. An invalid tenant value ends the attempt with an invalid-request error that names the setting. The precedence is agent, then tenant, then the host's connection settings.

**Secrets.** The Bedrock API key and the Anthropic key are the connection's `ApiKey`; `AccessKeyId`, `SecretAccessKey`, `SessionToken` and `SecretCustomHeaders` are host-only values to keep in user secrets, a secret store or an environment variable (`Runtime__CliAgents__Profiles__0__Connections__0__ClaudeCode__SecretAccessKey`). Instead of a value, `ApiKey` (of any CLI type), `SecretAccessKey`, `SessionToken` and `SecretCustomHeaders` can be `secret:<key>`: the key of a secret of the profile's tenant (the Secrets page of the console, the store API tools use), read when the attempt starts; a missing secret, or no secret store, fails the attempt as unauthorized with a message that names no value. `ApiKey` can also be `provider:<module>` (`provider:anthropic` for a Claude Code or OpenCode connection to Anthropic, `provider:openai` for Codex, `provider:openrouter` for OpenCode): the `ApiKey` of that **provider module** of the request's tenant (Admin > Modules), resolved when the attempt starts the way the module's chat client resolves it (host configuration `Modules__anthropic__ApiKey`, then the tenant's stored value; the stored value is decrypted). The module must be the connection's own provider (anything else is refused at startup); the connection's `BaseUrl` still applies (the module's `BaseUrl` is not read). A module without a key fails the attempt as unauthorized with `The anthropic provider module has no ApiKey configured for this tenant; set it under Admin > Modules.`, and the resolved key is scrubbed from diagnostics like any other value of the environment. The module need not be enabled for the tenant: only its key is read. None is returned by the administration API (the catalog lists the provider and models only), none appears in the arguments or generated files, and the stderr tail of a failed attempt is scrubbed of every value of the attempt's environment, and of each custom header value, before it is logged.

**Compose.** `compose.cli-agents.yaml` selects the provider with `LARI_CLI_PROVIDER` (`anthropic`, `amazon-bedrock` or `vertex-ai`); the Anthropic key defaults to `provider:anthropic` (the Anthropic provider module's `ApiKey`, see Secrets above); `LARI_CLI_API_KEY` or `ANTHROPIC_API_KEY` in the environment is an explicit override, and `LARI_CLI_KEY_FALLBACK=` (set, empty) keeps the key empty for Bedrock with AWS keys or a role and for Vertex:

```bash
# Amazon Bedrock with a Bedrock API key
LARI_CLI_TENANT=default LARI_CLI_PROVIDER=amazon-bedrock LARI_CLI_AWS_REGION=us-east-1 \
LARI_CLAUDE_MODEL=us.anthropic.claude-sonnet-4-6 LARI_CLI_API_KEY=<bedrock api key> \
  docker compose -f Lari/Lari.AI.Api/compose.yaml -f Lari/Lari.AI.Api/compose.cli-agents.yaml up --build

# Google Vertex AI with a service account file mounted into the container
LARI_CLI_TENANT=default LARI_CLI_PROVIDER=vertex-ai LARI_CLI_VERTEX_PROJECT=my-project LARI_CLI_VERTEX_REGION=global \
LARI_CLAUDE_MODEL=claude-sonnet-4-6 LARI_CLI_GOOGLE_CREDENTIALS_FILE=/run/secrets/gcp.json \
  docker compose -f Lari/Lari.AI.Api/compose.yaml -f Lari/Lari.AI.Api/compose.cli-agents.yaml up --build
```

The overlay also reads `LARI_CLI_CONNECTION`, `LARI_CLI_BASE_URL`, `LARI_CLI_AWS_ACCESS_KEY_ID`, `LARI_CLI_AWS_SECRET_ACCESS_KEY`, `LARI_CLI_AWS_SESSION_TOKEN`, `LARI_CLI_HAIKU_MODEL`, `LARI_CLI_DISABLE_PROMPT_CACHING` and `LARI_CLI_EFFORT`. The key file path of Vertex must be mounted by your own override file.

**Helm.** On a cluster the Bedrock credential is usually a role (IRSA) and the Vertex one a workload identity, so the variables are inherited, not stored:

```yaml
api:
  extraEnv:
    - { name: Runtime__CliAgents__Profiles__0__Connections__0__Provider, value: amazon-bedrock }
    - { name: Runtime__CliAgents__Profiles__0__Connections__0__Models__0, value: us.anthropic.claude-sonnet-4-6 }
    - { name: Runtime__CliAgents__Profiles__0__Connections__0__ClaudeCode__AwsRegion, value: us-east-1 }
    - { name: Runtime__CliAgents__Profiles__0__Connections__0__ClaudeCode__InheritEnvironment__0, value: AWS_ROLE_ARN }
    - { name: Runtime__CliAgents__Profiles__0__Connections__0__ClaudeCode__InheritEnvironment__1, value: AWS_WEB_IDENTITY_TOKEN_FILE }
    - { name: Runtime__CliAgents__Profiles__0__Connections__0__ClaudeCode__TenantOverridable__0, value: EffortLevel }
    # Vertex AI instead: Provider vertex-ai, ClaudeCode__VertexProjectId, ClaudeCode__VertexRegion and, when a
    # key file is mounted, ClaudeCode__InheritEnvironment__0 GOOGLE_APPLICATION_CREDENTIALS (GKE workload identity
    # needs no variable: the CLI reaches the metadata server itself, which Lari does not block)
```

The snippet follows the chart's `extraEnv` key and the service account annotations of your own IRSA setup.

**Deliberately not set.** `ANTHROPIC_MODEL` (the agent's model is passed as `--model`); `ANTHROPIC_SMALL_FAST_MODEL` (deprecated; use `HaikuModel`); the CLI's default-model variable; the Mantle endpoint and Microsoft Foundry (their enabling variables and settings); the CLI's switch for its AWS credential cache; the `modelOverrides`, `availableModels` and `awsAuthRefresh` settings (the generated configuration directory is private and empty); any variable that turns telemetry or non-essential traffic back on: `DISABLE_TELEMETRY`, `DISABLE_ERROR_REPORTING`, `DO_NOT_TRACK` and `CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC` stay on for every attempt. The CLI's `ANTHROPIC_CUSTOM_HEADERS` is available only as the host-side `SecretCustomHeaders`. The home, temp, `CLAUDE_CONFIG_DIR`, `LARI_BRIDGE_TOKEN` and `PATH` are Lari's and cannot be replaced by a setting or an inherited name. A false switch is never emitted, because the CLI treats any value of `DISABLE_PROMPT_CACHING` as on, even `0`.

## Extensions

Everything below is off by default and does not loosen the defaults: a process with a minimal environment, every native CLI action denied, and only the bridge tools allowed. Design rationale: [technical specification](anthropic-and-cli-agents.md).

### Structured output

`OutputSchema` on the profile (a JSON Schema as text) goes to Claude Code (`--json-schema`) and to Codex (`--output-schema`, in a file of the attempt). OpenCode cannot enforce a schema, and the profile is rejected at startup. Lari also validates the final text: if it is not JSON that satisfies the schema, the run fails with `ProviderError` and a message with the path of the violation, never the value. The text has already been streamed at that point, so a client must treat the failure as final. The validator only accepts `type`, `enum`, `const`, `properties`, `required`, `additionalProperties: false`, `items` and numeric, length and item-count limits; any other keyword (`$ref`, `oneOf`, `pattern`...) is rejected at startup instead of being half enforced. With `--json-schema`, Claude Code returns the answer in `structured_output`, and the parser uses it when `result` is empty (verified with a fixture; the real model flow was not exercised). Verified with the real Codex: conforming JSON passes, free text fails the run.

### Typed workspace operations

`Workspace.Enabled` on the profile offers the bridge tools `workspace_read_file`, `workspace_list_dir`, `workspace_write_file` and, when commands are allowed, `workspace_run_command`; the CLI's own shell and editors stay denied. All four need the run's user to hold `lari.tools.execute` (an `administrator` passes; a `viewer`, a run without a user and an unknown user do not), and `workspace_write_file` and `workspace_run_command` also need `lari.tools.files.write`, like the built-in `write_file` (a command writes whatever its program writes, so this holds for every allowlisted command): a user without it (the built-in `Operator` profile) can read and list but gets neither tool, so attempts run by that user run no commands and hand no files back. The permission is checked on every call, so revoking it applies to a running attempt, and without it the tools are not listed, a call is refused before any approval is requested and no bridge is started for them. The check goes through the gateway the runtime hands to the attempt (`ICliWorkspaceAccess`); a custom gateway that wraps it must forward that interface, otherwise the workspace tools are refused. Each call is validated before any effect: relative paths with `/`, no `..`, drive, `~` or link in any component; limits on bytes per file, per attempt and on listed entries; commands only from the operator's list (`Workspace.Commands`: `Name`, absolute `Executable`, fixed `Arguments` and, optionally, an `ArgumentPattern` each extra argument must match entirely, `MaxExtraArguments` (default 4) and `AllowOptions`; `CommandTimeoutSeconds` (default 30) and `MaxCommandOutputBytes` (64 KiB) bound each run), with an empty environment, a timeout and process-tree termination. Each operation publishes `ToolCallRequested` and `ToolCallCompleted` on the run with a summary (for example `write notes.txt (12 bytes)`, never the content, the arguments or a command's output), counts against the run's `MaxToolCalls` and appears in `lari.cli.bridge_calls`, like any bridged tool. `ApprovalRequired` (default `write_file` and `run_command`) requires approval; the configuration binder only appends to that default, so it cannot be loosened through configuration.

`workspace_write_file` refuses paths reserved for CLI configuration, before any approval is requested: any path with a `.claude`, `.codex`, `.opencode` or `.git` directory segment, and files named `CLAUDE.md`, `CLAUDE.local.md`, `AGENTS.md`, `opencode.json`, `opencode.jsonc` or `.mcp.json` at any depth (compared ignoring case). A write there could be loaded by the next attempt in a kept workspace. The `AGENTS.md` and `opencode.json` that Lari generates for an attempt are written by the plan factory, not through this tool, and stay in the workspace. The deny list does not cover what an allowlisted `workspace_run_command` can write: an operator must not allowlist a command that can write arbitrary files.

### Durable approvals

An operation that requires approval does not run on the first request: Lari records a pending request (a hash of the arguments and a readable summary, never the arguments, and the id of the run that asked) and the attempt ends there: the CLI process is cancelled and the run moves to `WaitingForApproval`, exactly like a model-loop run waiting for a tool approval. A human decides at `GET api/lari/cli-approvals` and `POST api/lari/cli-approvals/{id}/approve|reject|revoke` (members decide on their own requests, administrators on the tenant's; every decision goes to the audit trail). The identical request that follows consumes the approval exactly once; different arguments, user, session or tenant do not use it, and rejection, expiry (`ApprovalMinutes`, default 60) and revocation prevent the effect even after an approval. Losing the worker never repeats an effect, because the record is the source of truth.

The approval key is a hash of the profile id and revision, the operation, and the canonical request: for a command its name, the configured executable, its fixed arguments and the extra arguments; for a write the path and a hash of the content. An approval given under one profile, one revision of it, or one executable is therefore not consumed by another. Changing a profile's allowlist without bumping its `Revision` does not change the key for a command whose executable and arguments stay the same. A run without a chat session cannot use an approval-required operation: it answers that the operation needs a chat session and records no request, because an approval is bound to a session.

Order of checks: everything that can be decided without an effect is checked before the approval is consumed (path rules, reserved names, size, a write whose parent is a file or whose target is a directory), so a request that could never succeed neither spends nor requests an approval. A failure after the approval was consumed (a file system error while writing, a command that fails) does not restore it, because the effect may have partly happened; the CLI gets a fixed "file system error" result, never the exception text (it carries host paths).

**Pause and resume.** A CLI process cannot be suspended across a human decision, so a pause ends the attempt and the resume starts a new attempt on the same run (same run id, one ledger entry per attempt).

1. The workspace gateway asks the attempt's usage object for a pause when it creates or finds a pending request (the first request of an attempt wins). The backend cancels the process like a cap breach and ends the stream with `CliAttemptPausedException`; usage measured so far is settled and the budget hold is released. With `Resume.Enabled`, the CLI's own session is committed, not discarded, so the next attempt can continue it.
2. The run is parked: its checkpoint records the pending approval (`CliApprovalId`, the pause count, `WaitingForApprovalCallId` = the approval id) and the run publishes one `ApprovalRequested` event with `toolCallId` (the approval id), `toolName` (`workspace_write_file` or `workspace_run_command`), `summary`, `risk` and `requiresApproval`. The event never carries arguments or file content. The text the attempt produced is saved in the conversation, so the next attempt sees it.
3. Deciding works through the run-level endpoints (`POST api/lari/runs/{runId}/approvals/{toolCallId}/approve|reject`, the hub's `ApproveTool`) and through `POST api/lari/cli-approvals/{id}/approve|reject`; all of them record the decision on the approval and on the run, and the approval endpoints start the resume. A decision made at `cli-approvals` for an approval whose run is waiting answers `{ "id", "state", "resumed": true }`; for an approval with no waiting run (for example one created before this behavior, or a run that already ended) it keeps the earlier answer with a `resume` request that a client posts to `POST api/lari/runs`.
4. The resume claims the run (`WaitingForApproval` to `Running`) and runs a new attempt through the same path as the first one: budget admission, caps, containment, hold and settlement. The prompt tells the CLI the decision: after an approval it asks the CLI to repeat the identical operation, which consumes the approval once (a `write_file` request carries the exact content, up to 8,000 characters, so the reviewer sees what will be written and the new attempt can repeat it character for character; a larger file carries only its size, and a model that regenerates it ends the run with `too_many_approval_pauses`); after a rejection it says the request was rejected and not to repeat it. A budget that is exhausted at the resume refuses the run with `BudgetExceeded`.
5. A decision made on the approval record alone (for example a revocation through `cli-approvals/{id}/revoke`) is followed by the run the next time it is decided or resumed: an approved or rejected record becomes the run's decision, a revoked or expired one ends the run `Failed`; an approval that cannot be found never ends a run.
6. Each pause counts. A run that pauses more than `MaxApprovalPausesPerRun` times fails with one `RunFailed` event ("too many approval pauses") and the last approval is revoked.
7. An approval that expires (`ApprovalMinutes`) while the run waits ends the run `Failed` with one `RunFailed` event (reason `approval_expired`) when the next decision attempt or resume sees it; cancelling a waiting run (`CancelWaitingRunAsync`) ends it `Cancelled` and revokes the pending approval, so a later decision is refused. The checkpoint and the approval record are durable: any replica sharing the persistent run, approval, session and message stores can decide and resume, also after a restart (with in-memory stores a restart loses the run, as before).

A run that asks for an approval stays `WaitingForApproval` rather than ending, so a client that polls for a terminal state must handle the paused state (the model loop requires the same). A run without a chat session still cannot use an approval-required operation.

Storage: the default is in memory (lost on restart, which only denies, never permits). With `AddLariMongoPersistence` (collections `cli_approvals` and `cli_sessions`) or `AddLariPostgresPersistence` (tables `lari_cli_approvals` and `lari_cli_sessions`), the `ICliApprovalStore` and `ICliSessionStore` ports (in `Lari.AI.Core`) use the database: consuming an approval and taking a session lease are atomic conditional updates, expired approvals are removed (a TTL index on MongoDB; on PostgreSQL, each new request purges records expired more than 7 days ago), and the same contract suite runs in memory and against a real MongoDB and PostgreSQL. There is no Redis adapter.

### External session resume

`Resume.Enabled` (Claude Code and Codex; not OpenCode) keeps one CLI session per Lari session, in `SessionsRoot/<id>` (default `WorkspaceRoot/sessions/<id>`); a resumed attempt sends only the new turn (Claude Code: `--resume`; Codex: `exec resume <thread>`, with the read-only sandbox coming from `config.toml`). Resume only happens if the session has not expired (`TtlMinutes`), was created by the same profile, connection, revisions and model, and the cursor equals the one the previous turn committed. The cursor is a hash of that turn's last exchange (the message before the user message and the user text), not a message count, so it keeps matching once the history window of 50 messages stops growing and changes when an earlier exchange is edited; sessions stored with the former count fail the comparison once and replay; any divergence (edit, regeneration, connection change) discards the old session and sends the history again. A lease prevents two simultaneous resumes (the second runs without persisting); a failed attempt deletes the session; the janitor removes expired ones (with several replicas every pod sweeps the shared folder, and a session another pod removed first is not an error), and deleting the conversation (`DELETE api/lari/sessions/{id}`) removes the external session and its directory. The directory holds the CLI's transcript. Set `SessionEncryptionKey` (base64, 256 bits; keep it in user secrets or a key vault) and Lari keeps each session as one AES-256-GCM file (`<id>.sealed`) between attempts, written and read in 64 KiB chunks so the memory used does not grow with the session (each chunk has its own tag and binds the session id, its position and whether it is the last; a file sealed by an earlier version is still restored, an earlier version cannot read the new format): the plaintext directory exists only while an attempt runs, a file that fails authentication is deleted and the history is sent again instead of resuming. Without a key the directory stays in plaintext, so put `WorkspaceRoot` on protected storage. The workspace of a resumable session also persists between turns. Verified with the real Claude Code and the real Codex: the earlier turn reaches the model through the CLI's own session and Lari's history is not sent again.

### Attachments, citations and delegation

**Attachments.** `Attachments.Enabled` on the profile (it needs `Workspace.Enabled`, because the CLI reads them through `workspace_read_file`) accepts the files a caller uploaded and attached to a run. `POST api/lari/runs` validates each `fileId` against the caller's tenant, user and session (the same check the Lari agents use), records the ids on the run (`AttachmentFileIds`, kept by the MongoDB store and carried through resume and re-dispatch) and, for a CLI agent, does not add `read_file` instructions to the prompt. On a profile with a workspace, a run with attachments whose user lacks `lari.tools.execute` fails (`PolicyDenied`) before the process starts, because the CLI could not read them. The execution plan then fetches every file through `IAgentFileStore` with that identity (so the store's ACL decides, never a path from the caller), checks the profile limits (`MaxFiles`, `MaxFileBytes`, `MaxTotalBytes`, `AllowedExtensions` (a list written in the configuration replaces the default list instead of adding to it) matched ignoring case, strict UTF-8 text only: a byte-order mark is removed and the stored copy and its hash are of the decoded text), copies it to `attachments/NN-name` in the attempt's workspace and appends a manifest (path, size, SHA-256 prefix) to the attempt's instructions. The workspace gateway refuses writes under `attachments/`. Once the attempt has ended the run records one `AttachmentsStaged` event with the staged files (file id, name, workspace path, size and the full SHA-256 of the copy), so the lineage of what the CLI could read is part of the run. `POST api/lari/runs` answers `400` (through the `ICliAttachmentPolicy` port, implemented over the profile options) when the agent's profile does not enable attachments, when there are more files than `MaxFiles`, or when a file is sent inline (`Content`) instead of uploaded; no session or run is created. A run with attachments on a profile that does not enable them, a file the caller cannot read, an over-limit file or a binary file fails before the process starts.

**Knowledge collections and memory.** An agent with `KnowledgeBases` gets `search_knowledge_base` and `search_document` through the bridge without declaring them (the same rule as the model loop), and its prompt names the collections so the first search can pass one as the `collection` argument. The tools still need `lari.tools.execute`; a user without it gets neither the tools nor the prompt text. `search_memory` is offered when the agent declares it (or a pre-activated skill grants it) and the prompt then tells the model to search memory before answering that it does not know; memory is scoped to the calling user, so another user's run finds nothing of the first user's. Claude Code attempts run with `CLAUDE_CODE_DISABLE_AUTO_MEMORY=1`: the CLI's own file-based memory would tell the model to write files with an editor the host denies, and durable memory belongs to the host (`save_memory` is a Write tool and is not exposed through the read-only bridge).

**Citations.** Calls to the host's `search_knowledge_base` and `search_document` tools through the bridge produce a `CitationsRecorded` run event: document id, chunk, title, section and the SHA-256 of the passage, parsed by the runtime from the authorized tool result (at most 20 per call; never the passage text). The `search_knowledge_base` text is read from the tail of each block header (the last `documentId`), so a title that imitates the metadata cannot change the document id; the `search_document` result is JSON and is read as such. The tool does not return structured citations. A CLI cannot add or alter a citation, and the event is tenant-scoped like every run event. The trace view shows it.

**Delegation.** `Delegation.Enabled` (Claude Code and Codex profiles) adds the bridge tool `delegate_to_agent` (`agent`, `task`), at most `MaxDelegations` times per attempt (default 3; the effective limit is the lower of `MaxDelegations` and the runtime's `MaxChildAgents`). A refused request (malformed arguments, unknown or ambiguous agent) does not use that limit, but after a few of them the attempt gets "Too many refused delegation requests". It reuses the model loop's rules: only the agent's own delegation targets (explicit, first-level or discovered), enabled, same tenant, and permitted to the caller; the child runs with the caller's tenant and user, the delegation depth and cycle limits, the child agent's own budgets and tool authorization, and no parent chat history. Its events appear in the parent run (`DelegationStarted`/`DelegationCompleted` and the projected child events) while the child runs, even when the CLI itself is silent; cancelling the attempt ends the stream. A child that needs a human approval (a model-loop agent with an approval-gated tool) is not cancelled: the parent attempt ends and the parent run waits for the child through the same `WaitingForDelegation` pause as a model run, then continues with a new attempt whose prompt carries the child's result once the child has been approved and has finished (or has been cancelled or has failed, which the prompt says). That needs a chat session on the parent run; a run without one still cancels the child and tells the CLI. A delegated child runs without a chat session (it receives only the task), so a delegated CLI agent cannot use approval-required workspace operations: it is told that the operation needs a chat session. The targets are resolved once per attempt, together with the caller's permission check, so a permission that changes while the attempt runs is not seen until the next attempt. Codex gets `tool_timeout_sec` equal to the attempt timeout so a long child is not abandoned.

Artifacts (files an attempt produces) are described next.

### Artifacts

`Artifacts.Enabled` on the profile (it needs `Workspace.Enabled`, because the CLI writes through `workspace_write_file`) keeps the text files an attempt hands back. The CLI writes them under the reserved directory `artifacts/` of its workspace with the same tool as any other write, so each write keeps its path rules, its limits and, by default, an approval. `workspace_write_file` accepts `artifacts/` only for a profile that collects them: with `Artifacts.Enabled=false` a write there is refused like any other reserved path (before this option existed the directory was an ordinary one; **behavior change**), and the directory name itself is never writable as a file. The `attachments/` ban is unchanged. A profile that collects artifacts adds a short instruction to the attempt's prompt about the directory, when the user may use the workspace tools.

- **Collection.** Only an attempt that completed successfully collects (a failed, cancelled or paused attempt stores nothing and publishes no `ArtifactProduced` event; the files are dropped with the workspace). The runtime then walks `artifacts/` up to three directory levels deep, never follows a link, applies `MaxFiles`, `MaxFileBytes`, `MaxTotalBytes` and `AllowedExtensions`, requires strict UTF-8 text (binary artifacts are out of scope), hashes each file (SHA-256 of the text without a byte-order mark) and saves it through `IAgentFileStore.SaveAsync` for the run's tenant and user, attached to the run's chat session when it has one. It then empties `artifacts/`, so a kept workspace (`Resume.Enabled`) does not hand the same files to the next attempt. A file that violates a limit, the extension list, the text rule or the depth limit, or that the store could not save, is skipped and listed with a reason (`link`, `extension not allowed`, `too many files`, `file too large`, `total size exceeded`, `not UTF-8 text`, `too deep`, `unreadable`, `could not be stored`), never silently dropped.
- **Event and record.** At most one `ArtifactProduced` event per attempt carries `Data { files: [{ fileId, name, workspacePath, bytes, sha256 }], skipped: [{ name, reason }] }`, parallel to `AttachmentsStaged`. The metadata and access record of each stored file (`RunArtifactRecord`: tenant, run, file id, name, path, size, hash, owner user, session, creation time) is written through the Core port `IRunArtifactStore` (in memory by default; collections `run_artifacts` with `AddLariMongoPersistence`, table `lari_run_artifacts` with `AddLariPostgresPersistence`; there is no Redis adapter, so a Redis-only host keeps the in-memory default). The file bytes stay in the file store, and the persistence packages do not reference `Lari.AI.Storage`.
- **Download.** `GET /api/lari/runs/{runId}/artifacts` lists the records of the run and `GET /api/lari/runs/{runId}/artifacts/{fileId}` streams one file (see the [API reference](../api/index.md#get-apilarirunsrunidartifacts)). Both apply the run's own access rule (its tenant, and the owner or an Administrator) and read only a file recorded for that run: a file id that exists but was not recorded for the run, another user's run and another tenant are all `404`. The content type is always `text/plain; charset=utf-8` with `Content-Disposition: attachment` and `X-Content-Type-Options: nosniff`, so a stored `.json` or `.md` is never rendered as a page.
- **Retention.** Artifacts follow the file store's retention (`Runtime:Tools:UploadRetentionHours`, default 24 hours, removed by `AgentFileCleanupService`), and the records expire with them (`RunArtifactCleanupService`): artifacts are short-lived unless the host raises that value, and a download after expiry is `404`. Durable object storage for artifacts (through `Lari.AI.Storage`, which handles files and objects only) is an open follow-up, not part of this feature.
- **Pauses.** A run that pauses for an approval collects artifacts only at the attempt that completes successfully. Files written before a pause live in the session workspace only when `Resume.Enabled`; otherwise the CLI has to write them again after the resume.
- **Trace.** The trace view lists the kept files with a download button (an authenticated request) and the files that were not kept with their reason.

## Security and known limits

- Isolation is by process and directory, **not** by container. Run the host on a dedicated worker, with an unprivileged user and restricted egress, before exposing it to untrusted tenants.
- The CLIs could run their built-in tools inside the private workspace if the generated configuration were loosened; by default Codex runs with a read-only sandbox, Claude Code with `--tools ""` and OpenCode with every action denied. Reconfirm the flags on the exact version you pin, because they change between releases.
- The end-to-end tests use scripted models and, for OpenCode, a free hosted model, not paid provider accounts (see the [qualification status](#qualification-status)). Run the acceptance journey (three turns, reload, cancellation) with your version and a real key before releasing a profile.

- With `BudgetContainment: Gateway` the real provider key and the configured upstream URL do not enter the CLI's environment, arguments or generated files; the CLI holds only a random per-attempt token that is valid for the gateway of that attempt. The gateway listens on loopback only, but any local process of the same host that learns the token (it is in the CLI's environment) can use the allowance of that attempt until it ends.

## Rollback

Set `Runtime:CliAgents:Enabled=false` (or remove the type's profile): the backend ceases to exist and executions of CLI agents fail with "backend is not available", without affecting `lari` agents.

## Direct Anthropic provider

`builder.Services.AddAnthropic()` registers the `anthropic` module (parameters `ApiKey`, `Model`, `BaseUrl`, `ApiVersion`, `WorkspaceId`, `PromptCaching`, `ThinkingBudgetTokens`; `AnthropicServiceExtensions.cs`), configurable per tenant under Admin → Modules. It covers `POST /v1/messages` with SSE streaming, tools and usage/cache. See also the [provider guide](../providers/index.md#anthropic-lariaiprovidersanthropic).

### Pricing and cache

The Messages API does not publish prices, so the distribution embeds no table. Configure it per model (USD per 1M tokens); a model without a complete price has an unknown cost instead of zero:

```json
{ "Modules": { "anthropic": { "Pricing": {
  "<model-id>": { "Input": 3, "Output": 15 }
} } } }
```

A model that has neither a seed nor an entry here is unpriced: its calls are recorded without a cost (never as free), warned about once and optionally blocked under a cost budget (`Lari:Billing:UnpricedModelPolicy`, see [Billing and pricing](../core/billing-and-pricing.md)). The seed also covers the aliases `claude-sonnet-4-5`, `claude-haiku-4-5`, `claude-opus-4-5`, `claude-opus-4-1`, `claude-opus-4` and `claude-sonnet-4`; `claude-mythos-preview` needs an entry. `CacheRead`, `CacheWrite` and `CacheWrite1h` are optional and default to 0.1×, 1.25× and 2× of `Input` (Anthropic's documented rates for a read, a 5-minute write and a 1-hour write); provide them to override. Usage is counted without double counting: Anthropic's `input_tokens` already excludes the cache, and each part is charged once at its own rate.

The module parameter `PromptCaching` (default `true`) controls Anthropic prompt caching for the direct provider (automatic top-level breakpoint by default; `CacheMode`, `CacheTtl`, `CacheControlSupported` and `CacheTools` refine it, see [Providers: Anthropic](../providers/index.md#prompt-caching)). A cache write costs more than normal input, so set it to `false` for prompts that are not reused.

### Extended thinking

The module parameter `ThinkingBudgetTokens` (empty by default = off) is described by the module as a legacy manual thinking budget for older Claude models; for current models prefer the agent's own reasoning settings (`AgentDefinition.ReasoningEffort` and `ReasoningOutput`). When set, it turns on extended thinking with that token budget. It must be at least 1024 and below `max_tokens`; otherwise the request is rejected with `InvalidRequest`. While it is on, `temperature`, `top_p` and `top_k` are not sent, and a forced `tool_choice` is rejected by the API.

- The reasoning text arrives as `ReasoningDeltaProduced`. Signed blocks (`thinking` with `signature`, and `redacted_thinking`) do not appear in events or in the public API: they live in a single opaque value (`TextReasoningContent.ProtectedData`, prefix `anthropic-thinking:v1:`) that the runtime accumulates and persists with the assistant message.
- On the next round, in order and unchanged, the blocks are sent again before the tool calls, as Anthropic requires. Protected data from another provider, or tampered data, is dropped instead of being sent.
- Persistence uses the message's existing `AIContents`, with no new schema. The tests use scripted streams; confirm against the real API before relying on resume after a reload.
