← [Runtime](index.md)

# Background tools

A **background tool** is a tool whose calls do not run inside the model turn. When the model calls one, the runtime records a durable **background action** and hands the model an action id at once; the run carries on and finishes without waiting. A person decides the action when the tool needs approval, a hosted **executor** runs it later, and the result is **never** pushed back into the run: the model reads it in a later turn with the built-in tools `get_background_action` and `list_background_actions`.

Use it for work that is slow, that should be approved by someone who is not in the conversation, or whose answer the conversation does not need straight away (sending a message, filing a ticket, starting a long job). Keep the default inline mode for everything the model needs the answer of in the same turn.

Project: `Lari.AI.Runtime` (service, executor, tools, in-memory store) and `Lari.AI.Core` (`BackgroundAction`, `IBackgroundActionStore`, `ToolExecutionMode`); durable stores in `Lari.AI.Persistence.MongoDB` and `Lari.AI.Persistence.PostgreSql`; HTTP in `BackgroundApprovalsController`.

## Inline and background compared

| | Inline (default) | Background |
| --- | --- | --- |
| Declared with | nothing, or `ExecutionMode = Inline` | `[LariTool(ExecutionMode = ToolExecutionMode.Background)]`, or the "Execution" select of an API tool or MCP tool |
| A tool that needs approval | The run pauses in `WaitingForApproval` until a decision | The run does **not** pause; the action waits in `PendingApproval` |
| A tool that needs no approval | Runs inside the turn | Runs in the background, queued at once (`Approved`) |
| What the model gets at once | The tool result (after the approval, if any) | `{"actionId":"bga_...","status":"PendingApproval"}` (or `"Approved"` when no approval is needed) and a note that the result will not be added to the conversation |
| Who runs the tool | The run loop | The background executor (a hosted service), with a lease |
| Approval resumes the run | Yes (the decision continues the run in the background) | **No**: it only clears the action for the executor |
| Where the result goes | Back to the model in the same run | Onto the action; the model reads it with `get_background_action` |
| Timeout | The tool's own, never above `Runtime:Limits:MaxIndividualToolDuration` (environment form `Runtime__Limits__MaxIndividualToolDuration`, default 60 seconds) | The tool's own, else `ExecutionTimeout` (10 minutes); the per-call run limit does not apply |
| Retries | None | None, unless the tool is retry-safe and marks the failure retryable, or the failure came before the tool started (see [Guarantees](#guarantees-and-non-guarantees)) |
| Decided in | Chat, run trace, Approvals screen (`/api/lari/runs/{runId}/approvals/...`) | Approvals screen (`/api/lari/approvals/background/{actionId}/approve` and the other decisions) |
| Events | `ApprovalRequested`, `ToolCallStarted`, `ToolCallCompleted` | `ToolCallCompleted` with the action id, then `BackgroundAction*` events on the run's stream |

Inline tools behave exactly as before; nothing in this page changes them.

## Declaring a background tool

- **Code.** `[LariTool("send_email", Risk = ToolRisk.Write, RequiresApproval = true, ExecutionMode = ToolExecutionMode.Background)]`. `Idempotent = true` declares that running the same call twice has the same effect as once; see [retries](#guarantees-and-non-guarantees). `ToolDescriptor.ExecutionMode` and `ToolDescriptor.IsIdempotent` carry the same values.
- **API tools and MCP tools.** `executionMode` (`Inline` or `Background`) on `POST/PUT /api/admin/integrations/api-tools` and `PUT /api/admin/integrations/mcp-servers/{id}/tools/{name}`, and the "Execution" select of the console ("Run inline" / "Run in background after approval"). An omitted or `null` value keeps the stored mode on update (`Inline` on create); a tool saved before the field existed reads as `Inline`. Discovery of an MCP server keeps the mode, as it keeps the approval and risk settings. The mode is stored with the tool in every integrations store (in memory, MongoDB, Redis).

**The rule.** A background tool *always* creates a durable action. If `ToolDescriptor.EffectiveRequiresApproval` is true (`RequiresApproval`, or a `Destructive` or `Privileged` risk) the action waits for a decision in `PendingApproval`. If not, the executor runs it right away; the action starts as `Approved` with the decision recorded as the system's ("The tool does not require approval."). Validation, authorization and the visibility check happen when the model calls the tool, as for any tool: a call with invalid arguments, or one the user may not make, is refused in the turn and records nothing.

A background tool is only offered where the host registered background actions (`AddLariAgentExecutionRuntime` does). A host that built the runtime by hand without an `IBackgroundActionService` refuses the call with an error result and never runs the tool or pauses the run. A background tool is **refused**, with an error result, in a deterministic plan step and through the external CLI tool bridge: both wait for the result of the call, which a background tool does not give, so nothing is recorded or run there.

## What the model sees

The result of the call, immediately:

```json
{ "actionId": "bga_Q1vK0mY7u2m9o8vN3yJ0yQ", "status": "PendingApproval", "message": "The action was recorded and is waiting for a person to approve it. ..." }
```

`get_background_action(actionId)` returns `{ actionId, toolName, status, requestedAt, decidedAt, finishedAt, decidedBy, reason, argumentsSummary, result, resultTruncated, resultReference, error, errorCode, progressPercent, progressMessage }`. `decidedBy` is `"system"`, `"user"` or `null`, never a user id. `result` is redacted and cut to 8,000 characters. `list_background_actions(status?, toolName?, since?, limit?, cursor?, currentSessionOnly?)` lists the actions of **this agent for this user in this tenant**, newest first, without results, 10 per page by default (at most 50) with a `nextCursor`.

Both tools are `ReadOnly`, need no approval and run inline. They are offered to an agent together with its first background tool; an agent can also list them explicitly in its tools. Chat shows "Checking background action ${actionId}" and "Listing background actions".

Scope rule: an action is visible to the model only when tenant, user **and agent** all match the run asking. An id of another tenant, user or agent, an unknown id and a malformed id all answer with the same `not_found` result, so existence is not revealed.

## Life of an action

```mermaid
stateDiagram-v2
    [*] --> PendingApproval: tool needs approval
    [*] --> Approved: tool needs no approval
    PendingApproval --> Approved: approve
    PendingApproval --> Rejected: deny (reason required)
    PendingApproval --> Cancelled: cancel
    PendingApproval --> Expired: no decision in PendingExpiry
    Approved --> Running: executor claims (lease)
    Approved --> Cancelled: cancel before it starts
    Running --> Cancelled: cancel asked and the call stopped
    Approved --> Failed: refused before running
    Running --> Succeeded
    Running --> Failed
    Running --> Approved: retry (retry-safe tools only)
    Succeeded --> [*]
    Failed --> [*]
    Rejected --> [*]
    Cancelled --> [*]
    Expired --> [*]
```

Illegal moves are refused by `BackgroundAction` (`InvalidBackgroundActionTransitionException`) and by the compare-and-set of the store. Statuses are stored as numbers: only append members.

The record (`BackgroundAction`) holds: an opaque id (`bga_` and 128 random bits, never sequential), tenant, requesting user, agent (and name), run, root run, session, tool call id, tool, risk, status, requested time, expiry, idempotency key, a redacted and size-capped **arguments summary**, the **full arguments encrypted** with `ISecretEncryptionService` (stored as text without an IV only when the host has no encryption service; dropped as soon as the action ends), who decided and when and why, start and finish times, attempts, the capped redacted **result** (with `ResultTruncated` and a `ResultReference` to the tool-output file when the tool's output was large), the error and its code, the lease (owner, expiry, fencing token), the retention time and a version number.

A tool call is recorded once per `(tenant, run, tool call id)`: a replayed model round returns the same action instead of creating another.

## Approval

Decide in the Approvals screen or with the endpoints below. Access follows the inline approvals: an administrator reaches every action of the tenant, any other user the actions they requested; anything outside that scope answers `404`. A privileged tool needs `lari.tools.privileged` (or the Administrator role) to approve, and, as for an inline call, the user who requested a privileged action cannot approve it (`409`); denying and cancelling never need either. A tenant can require a second person for every approval, of any risk, at all three places a decision is taken (a paused run, a background action and a CLI approval request): list it in `Lari:ToolApprovals:SecondPersonTenants` (`*` for every tenant; empty by default). A tenant with one approver can name a backup for paused calls in `Lari:ToolApprovals:BackupApprovers:<tenant>` (a user id with an authenticator enrolled): the backup approves the privileged calls and background actions of that approver with a fresh code and a reason (denying a background action takes a reason only), never their own, and while the backup can act the requester cannot approve their own. The backup finds them at `GET /api/lari/approvals/backup` and decides an action at `POST /api/lari/approvals/backup/background/{actionId}/approve` or `/reject`; an expired action is not listed, and a personal or narrowed token gets `404`. A backup does not decide CLI requests, so it changes nothing about them. Deciding records `decidedBy`, writes a security audit entry and publishes a run event; approving does not touch the agent run.

| Endpoint | Effect | Answers |
| --- | --- | --- |
| `GET /api/lari/approvals/background` | List (`view=pending\|history`, `status`, `tool`, `agentId`, `limit`, `offset` 0 to 10,000) | `200` `{ items, hasMore, limit, offset }`, `400` |
| `GET /api/lari/approvals/background/{actionId}` | One action and its timeline | `200`, `404` |
| `POST .../{actionId}/approve` | `PendingApproval` to `Approved` | `200`, `403` privileged without the permission, `404`, `409` (also: a privileged action approved by its requester) |
| `POST .../{actionId}/deny` (body `{ "reason" }`, required, at most 500 characters) | `PendingApproval` to `Rejected`; the tool never runs | `200`, `400` no reason or too long, `404`, `409` |
| `POST .../{actionId}/cancel` (body `{ "reason" }`, optional, at most 500 characters) | `PendingApproval` or `Approved` to `Cancelled`; a `Running` action records the request and ends `Cancelled` once the call stopped | `200`, `400` too long, `404`, `409` (already finished) |

Request and response shapes are in the [API reference](../api/index.md#background-actions-apilariapprovalsbackground). A pending action past its expiry reads as `Expired` before the sweep reaches it and can no longer be decided.

A person who reaches another user's action but lacks the permissions its tool requires sees neither its arguments nor its result, and approving
answers `403`. An approval whose target no longer exists answers `409` `approval_target_missing`; deny it instead. Inline approvals follow the same two
rules.

A host can register `IBackgroundApprovalObserver` to be told when an action starts waiting for a decision (not again for a replayed request) and when it
stops (approved, denied, cancelled or expired), for example to send and withdraw a notice. It decides nothing, and its failure is logged without
changing the action.

## The executor

`BackgroundActionExecutor` is a hosted service (`ExecutorEnabled`, on by default). Every `PollInterval` it lists the approved actions whose retry time has come, claims up to `MaxConcurrency` of them and runs them. A **claim** is one compare-and-set on the action's version (`Approved` to `Running`, with the lease owner, a lease expiry, one more attempt and a higher fencing token), so two replicas cannot run the same action: one write wins and the other gets nothing. While the tool runs the executor renews the lease; if a renewal is refused (another process took the action over) the executor stops caring for it and does not write over the outcome.

Before it runs the tool the executor **revalidates**, with the original tenant, user, agent and run rebuilt into the tool call context:

- the tenant exists and is `Active`;
- the requesting user still exists, is active and has an active membership in the tenant, whatever the tool or agent require (a user deactivated, removed or suspended after the request fails the action with `user_inactive` and nothing runs). The check needs `IUserAccessStore` (and `ITenantMembershipStore` for the membership); an embedded host that registers neither has no accounts to check and skips it;
- the agent still exists, is enabled, and the user may still use it (`IAgentAccessPolicy`);
- the tool is still registered, enabled and its module enabled for the tenant (a disabled tool or module fails the action with `tool_unavailable`);
- the user is still active and holds the tool's required roles and permissions (the same `ILariAuthorizationService` as inline; a user who lost one fails the action with `authorization_denied` and an explicit message, and nothing runs);
- the arguments still pass the live schema (`invalid_arguments`);
- the tool's risk did not rise since the decision (`risk_changed`) and it does not now need an approval the action never had (`approval_now_required`);
- the user's, agent's or tenant's budget is not exceeded (`budget_exceeded`).

**Fairness.** One pass looks at up to 500 claimable actions and takes them round-robin across tenants (the oldest of every tenant before the second of any), and a tenant holds at most `MaxConcurrencyPerTenant` of this process's `MaxConcurrency` slots, so a tenant with a long queue cannot keep the others waiting. The per-tenant limit is per process: with several replicas a tenant can run up to `MaxConcurrencyPerTenant` actions on each. An action the limit skips stays queued and is tried again on the next pass.

Then it calls the same `IToolCallPipeline` as an inline call: rate limits and concurrency limits of the tool apply, the arguments are decrypted just before the call, secrets are resolved by the tool at execution time (the action never stores one), and the call is bounded by the tool's own `Timeout` or by `ExecutionTimeout`. Cost and usage a tool records (generation, embeddings) carry the originating tenant, user, session and run, so they land on the run that asked for the action; the executor itself adds no model cost.

The outcome is written on the action: `Succeeded` with the redacted, capped result, or `Failed` with a redacted error and a code. Events and audit entries follow (below). The result is never delivered to the run, the session or the chat.

**Progress.** A background tool tells how far it is with `await BackgroundActionProgress.ReportAsync(percent, message)` (`Lari.AI.Core.BackgroundActions.Domain`): `percent` is 0 to 100 (clamped) and `message` names the step (secrets redacted, at most 200 characters); either may be omitted. The executor opens the scope around the tool call, so the call needs no argument and does nothing outside a background call or when the action is not running. A report is stored on the action (`ProgressPercent`, `ProgressMessage`, `ProgressAt`, written under the same version check as the lease renewal), published as `BackgroundActionProgress`, shown by `get_background_action` and by `GET /api/lari/approvals/background` (`progressPercent`, `progressMessage`, `progressAt`). A report closer than `ProgressMinInterval` to the last stored one is dropped, a failure to store one never fails the tool, and a tool that never reports leaves the fields empty. The progress stays on the action when it ends.

The `@lari/web` chat turns the `BackgroundAction*` events of the run into one **job card** per action (`kind: 'job'` in the message timeline, rendered by `BackgroundJobCard`): waiting for approval, queued, running with the reported step and a progress bar, finished, failed with the reason, or ended without running (not approved, cancelled, expired). The card follows the events as they arrive and is not rebuilt from the stored history of a conversation that is opened again later; the job itself stays readable with `get_background_action` and on the approvals page.

**Sweeps** run every `SweepInterval`: pending actions past `PendingExpiry` become `Expired`; running actions whose lease ended (an executor died) are settled; finished actions past `ResultRetention` are deleted (the row, the result and the error with it; a large result saved by the tool-output materializer follows that file's own retention, 24 hours by default, not `ResultRetention`).

## Guarantees and non-guarantees

Guaranteed:

- **At most one executor runs an action at a time**, on any number of replicas, through the claim above.
- **At-most-once by default.** A tool that is not retry-safe is tried once. If its executor dies mid-call, the action becomes `Failed` with code `interrupted` ("It was not run again because the tool is not safe to repeat.") when its lease ends; it is not started again behind the user's back. A retry-safe tool (`ReadOnly` risk, or declared `Idempotent`) goes back to the queue instead, up to `MaxAttempts`, with a doubling wait from `RetryBackoff` (at most 10 minutes). Each retry uses its own tool call id (`<id>~<attempt>`), so the run's step record of an earlier attempt never answers it.
- **A failure before the tool starts is retried, whatever the tool does.** If a dependency fails while the executor is still checking the action (the tenant, agent, tool or budget lookups, the permission store, the step store refusing to begin the call), nothing ran, so the action goes back to the queue with the same backoff and ends `Failed` with code `executor_error` only when `MaxAttempts` are used up. The line is the pipeline's invocation stage: from the moment the tool may run, an exception, a timeout or a lost lease is never retried for a tool that is not retry-safe. A step store that fails while recording the outcome after the tool ran leaves the action `Failed`, and the tool is not run again.
- **Automatic retries only for a failure the tool itself marks retryable** (an error result with `IsRetryable`), only when the tool is retry-safe. A timeout, an exception and a shutdown are never retried automatically for a tool that is not retry-safe, because the side effect may have happened. A call the pipeline refused because of a rate limit did not run, so it is queued again whatever the tool does (it still counts as an attempt).
- **A decision is final**: cancel, approve and deny race through the same compare-and-set; the loser gets `409` and the winner's outcome stands. An action cancelled before it was claimed never runs. One that is running is asked to stop: the executor sees the request within its poll interval, cancels the call and ends the action `Cancelled` without trying it again. Part of the effect may already have happened, and a tool that ignores the request and succeeds keeps its `Succeeded` outcome.
- **Secrets are not stored** in the action: the summary masks sensitive-looking names, the result and error are redacted for credentials (bearer tokens, API-key shapes, JWTs, values of fields named like a password or token), and the full arguments are encrypted and dropped once the action ends.
- **The result is not returned to the run.** The model must ask for it.
- **A store outage while recording the request does not fail the run.** The model gets an error result for the call ("could not be queued in the background right now") and the run continues; the failure is logged with its type and message only, never the arguments.

Not guaranteed:

- **Exactly-once effects.** A tool that completed its effect and then lost its lease (a crash right after the effect, a network cut while recording) is reported as `interrupted` although the effect happened, and a retry-safe tool may run its effect twice. Design retry-safe tools to be idempotent.
- **Delivery of the result to the conversation**, or any notification of the user that the action ended.
- **Cross-process ordering of events.** Background events take their sequence from the same per-run counter the live run draws its own from (`RunSequenceLedger`, in the process), so a decision or a start published while the run is still emitting never shares a sequence with one of its events, and a client that reconnects with an after-sequence cursor skips nothing. The counter is process-local by default; when a shared `IRunEventSequenceAllocator` is registered (Redis, with the Redis bus) the run (for an agent that has a background tool or skills) and the notifier both draw from it, so a worker and an API node never pick the same sequence. The seed of a run that starts or resumes is the larger of the bus and the durable history. The reference host does not register the shared allocator yet.
- **A distributed rate limit.** The per-tool limits apply per process, as for inline tools.
- **Redaction of every secret.** Redaction is a safety net on top of "never put a secret in an argument or a result".

## Events and audit

Events (appended to `AgentRunEventType`, after the run's own events; they can be published after the run has ended, on the same run stream and in the trace, each with the next sequence of the run's counter in the publishing process; see the non-guarantees):

| Event | When | Data |
| --- | --- | --- |
| `BackgroundActionRequested` | In the turn, when the tool was called | `actionId, toolCallId, toolName, status, argumentsSummary, risk, requiresApproval, annotation` (a summary, never the raw arguments) |
| `BackgroundActionApproved` / `Rejected` / `Cancelled` | A decision | `actionId, toolName, decidedBy, reason` |
| `BackgroundActionStarted` | A claim | `actionId, toolName, attempt` |
| `BackgroundActionProgress` | The running tool reported progress (at most one a second per action, `ProgressMinInterval`) | `actionId, toolName, percent, message` (both null when the tool gave none) |
| `BackgroundActionSucceeded` | The tool finished | `actionId, toolName, attempts, resultTruncated` |
| `BackgroundActionFailed` | The action failed | `actionId, toolName, attempts, error, errorCode` |
| `BackgroundActionExpired` | No decision in time | `actionId, toolName` |

The turn itself also publishes `ToolCallCompleted` for the call, with `backgroundActionId` and `backgroundStatus` in its data. An action started inside a delegated child run is published on the root run's stream with the child as `SourceRunId`.

Hooks fire on `BackgroundActionRequested`, which is published inside the run's turn. The later events are published by the approval endpoints and the executor, outside any run context, so they do not trigger hooks (the stream, the trace and the audit trail carry them).

Security audit entries (`SecurityAuditAction`): `BackgroundActionRequested` (the requesting user), `BackgroundActionApproved`, `BackgroundActionRejected` (with the reason), `BackgroundActionCancelled`, `BackgroundActionExpired`, `BackgroundActionSucceeded` and `BackgroundActionFailed`; the entry's identifier is the action id. They are separate from `ToolApprovalGranted` and `ToolApprovalRejected`, so the inline approvals history lists inline decisions only.

## Configuration

Section `Lari:Runtime:BackgroundActions`. A value outside its range, or one that does not parse, stops the host at startup.

| Key | Default | Range | Meaning |
| --- | --- | --- | --- |
| `ExecutorEnabled` | `true` | | Run the executor and the sweeps in this process. Turn it off on replicas that only accept requests |
| `PendingExpiry` | `7.00:00:00` | 1 minute to 365 days | How long a pending action waits for a decision |
| `ProgressMinInterval` | `00:00:01` | 0 to 1 hour | The shortest time between two progress reports of one action that are stored and published; closer ones are dropped |
| `ResultRetention` | `30.00:00:00` | 1 hour to 3650 days | How long a finished action and its result are kept |
| `PollInterval` | `00:00:02` | 100 ms to 5 minutes | How often the executor looks for approved actions |
| `MaxConcurrency` | `4` | 1 to 64 | Actions this process runs at once |
| `LeaseDuration` | `00:01:00` | 10 seconds to 1 hour | How long a claim lasts without a renewal |
| `ExecutionTimeout` | `00:10:00` | 1 second to 24 hours | Longest attempt of a tool that declares no timeout |
| `MaxAttempts` | `3` | 1 to 10 | Attempts of a retry-safe tool (others run once), and of any action whose failure came before the tool started |
| `RetryBackoff` | `00:00:10` | 1 second to 10 minutes | Wait before the first retry; doubles each time up to 10 minutes |
| `SweepInterval` | `00:00:30` | 1 second to 1 hour | Expiry, crash recovery and retention sweeps |
| `MaxResultCharacters` | `32000` | 256 to 1,000,000 | Characters of a result kept on the action |
| `MaxPendingPerUser` | `100` | 1 to 200 | Actions of one user waiting for approval; a request over it is refused and the model is told |
| `MaxActivePerUser` | `50` | 1 to 200 | Actions of one user that are queued (approved, not started) or running; checked when the action is requested, whether or not it needs approval; a request over it is refused and the model is told |
| `MaxActivePerTenant` | `200` | 1 to 200 | The same bound for the whole tenant |
| `MaxConcurrencyPerTenant` | `4` | 1 to 64 | Actions of one tenant this process runs at once (see Fairness); the default equals the default `MaxConcurrency`, so a stock install is not slowed: lower it to keep slots free for other tenants |

The pending and active caps are checked atomically with the insert (`IBackgroundActionStore.CreateWithinLimitsAsync`: a per-tenant advisory lock in PostgreSQL, a per-tenant lease gate in MongoDB, the store lock in memory), so two replicas cannot both pass. A replayed request (same run and tool call id) is answered with the action already recorded, also when the cap is full, in the three stores; a store that keeps the default member of the interface counts and then inserts (not atomic across processes) and may refuse such a replay. A decision `reason` (deny, cancel, inline reject) is at most 500 characters; a longer one is refused with `400`.

Claim order is the same in every store: the time the action became due (`NextAttemptAt`, else the decision time, else the request time), then the id in ordinal order (`BackgroundActionOrdering`). A tool-name filter is trimmed and matched in full, ignoring case. The PostgreSQL table has a `decided_at` column for the order (added on start to an existing table; rows written before it order by request time); MongoDB sorts the claimable actions in the process, because the order is not one sortable field. The MongoDB store writes every timestamp in UTC, and so does every other MongoDB store of the package: the driver stores a `DateTimeOffset` as `{ DateTime (UTC), Ticks (local clock reading), Offset }` and compares those parts in turn, so two readings of one instant differ in `Ticks`, which would misjudge an inclusive or exclusive time bound. `LariMongoSerialization.Configure()` registers one serializer that writes the UTC reading for all of them, and the store also converts by hand, so it stays exact when a host switches that serializer off. Documents written before this may still carry another offset; they are read as the same instant and order by it, but a bound exactly on one (and a cursor taken from one) can be misjudged until `LariMongoDateNormalization.NormalizeAsync` has rewritten the collection's `RequestedAt`, `ExpiresAt`, `DecidedAt`, `StartedAt`, `FinishedAt`, `NextAttemptAt`, `LeaseExpiresAt` and `RetainUntil` fields (`background_actions`).

Text stored on an action (arguments summary, result, error, decision reason, annotation) has control characters other than tab, line feed and carriage return removed and unpaired surrogates replaced, because a PostgreSQL JSONB column rejects U+0000.

Storage: `IBackgroundActionStore`. The default is in memory, so actions are lost on restart; **the shipped API host uses the MongoDB store when `ConnectionStrings:Mongo` is set (the Compose and Helm installs set it), so pending actions (approvals waiting for a decision included) survive an API restart; without it they are lost when the API restarts, and replicas do not share them**; `AddLariMongoPersistence` registers `MongoBackgroundActionStore` (collection `background_actions`, indexes by tenant and idempotency key, tenant and status, tenant, agent and user, claimable, lease, expiry and retention) and `AddLariPostgresPersistence` registers `PostgresBackgroundActionStore` (table `lari_background_actions`, the action as JSONB under indexed columns). Both create their indexes at start (MongoDB) or on first use (PostgreSQL). A host that runs several replicas needs one of them, so the claim is shared.

## Security model

- **Tenant isolation.** Every read, listing and decision takes the tenant; another tenant's action reads as absent.
- **Who may do what.** The model: its own agent's actions for its own user (query tools). People: administrators for the tenant, others for what they requested; the privileged-approval permission for privileged tools, and never the requester for a privileged action; the decider is recorded and audited.
- **No ambient identity in the executor.** The run's tenant, user, agent and session are stored on the action and rebuilt; permissions are read live from the user store at execution time, so a revoked permission or a deactivated user stops the action.
- **Opaque ids.** `bga_` plus 128 random bits; knowing one id says nothing about another. Access is still checked on every use.
- **Bounded.** One user can have `MaxPendingPerUser` pending actions and `MaxActivePerUser` queued or running ones (`MaxActivePerTenant` per tenant), and a tenant runs at most `MaxConcurrencyPerTenant` at once per process; a run is still bound by `MaxToolCalls`; results are capped.

## Known limits

Known limits: the in-memory store is not durable, the retention sweep deletes the action rather than only its payload, and the agent's tool list is not re-checked at execution time.

See also: [Execution loop](execution-loop.md#approval-flow), [Tools, hooks and placeholders](../core/tools-hooks-placeholders.md), [Built-in tools](built-in-tools.md), [Host API](../web/host-api.md).
