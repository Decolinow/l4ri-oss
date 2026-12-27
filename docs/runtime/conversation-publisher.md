← [Runtime](index.md) · [Documentation home](../README.md)

# Publishing into a conversation: assistant messages and job progress

The in-process publisher, the in-memory and MongoDB message stores, the hub channel, the history cursor and the web client are implemented; what is not (a distributed sink, a PostgreSQL override) is listed under [Limits and follow-ups](#limits-and-follow-ups).

A host module that runs a long job (a generated video, for example) needs three things the chat did not have: a way to **add an assistant message to a session outside a run**, a way to **report progress**, and a channel that **delivers both to the open chat**. This page describes that port and channel. It knows nothing about any particular module; the media part itself is described in [User media store](../storage/user-media.md) and [Media in messages](../frontend/index.md#media-in-messages-mediaviewer).

## Purpose and boundary

- The module calls `IConversationMessagePublisher`. It must already have put the file in `IUserMediaStore` (the publisher does not check that a media id exists or belongs to the user: the viewer's access call checks the owner again on every read).
- The publisher stores the message, then notifies the open chat. The chat does not depend on any module and works without the channel: a closed tab reads the message from the history.
- Not included: moderation, publishing to channels, fan-out to other users, and a distributed session bus (see [Limits](#limits-and-follow-ups)).

## Capabilities

### `IConversationMessagePublisher` (`Lari.AI.Core.Conversations.Ports`)

```csharp
Task<ConversationAppendResult> AppendAssistantMessageAsync(
    string tenantId, string userId, Guid sessionId, string content,
    IReadOnlyList<MediaPart>? mediaParts, string correlationId, CancellationToken ct = default);

Task<ConversationProgressResult> PublishProgressAsync(
    string tenantId, string userId, Guid sessionId, MediaJobProgress progress, CancellationToken ct = default);
```

- **Ownership.** The session must exist for `tenantId` and belong to `userId`. A session of another tenant, of another user and an unknown id give the same answer, `SessionNotFound` (the repository's 404 rule: existence is not revealed). A session that has no owner (an old row with a blank user) is open to every user of the tenant, as it is for `GET api/lari/sessions/{id}/history`.
- **Idempotency per `(session, correlationId)`.** The message id is derived from the session id and the correlation id (SHA-256 of both, first 16 bytes), so the store's own unique key decides: the same pair never stores two messages, even from two replicas at the same time. A repeated call returns `AlreadyAppended` with the stored message id and cursor and raises **no** second event. If a process dies between the store and the event, the message is still in the history: an open chat finds it by polling or at the next subscription. Use the job id as the correlation id.
- **The message.** Role `assistant`, no run id, `Content` as given, `Metadata`: `mediaParts` (a JSON array of the parts, exact property names of the [`MediaPart` type](../frontend/index.md#media-in-messages-mediaviewer): `mediaId`, `kind`, `contentType`, `sizeBytes`, `fileName?`, `width?`, `height?`, `durationSeconds?`, `posterMediaId?`, `expiresAt`, `state`, lower-case `kind` and `state`, ISO 8601 `expiresAt`), `lari.correlation_id` and `lari.message_kind` = `published`. A media-only message (empty `content`) is allowed when it has at least one part.
- **Limits.** `content` at most 8,000 characters, at most 8 parts, correlation id and job id at most 128 characters, progress message at most 500, `percent` 0 to 100. A value outside these throws `ArgumentException`; the store is not touched.
- **What the model sees.** The message is part of the stored conversation, so the next run reads its text like any assistant message (it knows the video was delivered). Media parts are metadata and never reach the model. The history loader already repairs a window that starts mid-turn and tool calls without a result, and two assistant messages in a row are normal; a test covers a published message placed inside a tool turn.
- **Progress.** `MediaJobProgress { jobId, stage, percent?, message?, state }`, `state` is `running` (default), `succeeded`, `failed` or `canceled`. Progress is **ephemeral**: it is not stored in the conversation. The `SessionProgressTracker` (in process, optionally shared, see below) keeps the newest value per `(session, jobId)` with a per-job `revision` (strictly increasing), so a late subscriber sees where the job is and a client can ignore an older update that arrives after a newer one. An entry ends 30 minutes after its last update (a terminal state ends it after 2 minutes, so a reconnecting client still sees the failure), at most 20 jobs per session and 5,000 overall; the oldest are dropped. The chat retires a progress card when it receives a message whose `correlationId` equals the `jobId`, or a terminal `state`. Fases (`stage` values) are the host's words; the client shows them as given and the host can translate them (see below).

### Message store additions (`IChatMessageStore`)

Both are **default interface members**, like `IChatSessionStore.RenameAsync`, so a host store keeps compiling:

| Member | Contract | Default |
| --- | --- | --- |
| `AddIfAbsentAsync(message)` | Stores the message unless a message with the same id exists in the session; returns the stored record (with its `Sequence`) and whether it was created. | Reads the newest 1,000 messages and adds if the id is absent. Not atomic across replicas. |
| `GetAfterAsync(sessionId, tenantId, afterSequence, limit)` | Messages with `Sequence` greater than `afterSequence`, oldest first, at most `limit`. | Reads the newest 5,000 messages and filters. |

Overrides: in-memory (under its lock) and MongoDB (the message id is the document `_id`, a duplicate-key insert is turned into "already there"). PostgreSQL uses the defaults; see [follow-ups](#limits-and-follow-ups).

`Sequence` is assigned by the store, strictly increasing within one session, **not** necessarily contiguous (a failed insert leaves a gap in MongoDB; PostgreSQL's value comes from one global identity). A client must treat it only as an order and a cursor, never count on `n + 1`.

## Session channel

A second hub on the same endpoint family would duplicate authentication, so the methods live on `AgentRunHub` (`/hubs/lari/runs`) and use a new client method, `OnSessionEvent`. The existing `OnEvent` handler of a run never sees them.

`SubscribeRun` returns only when the run ends, and a connection runs one hub invocation at a time (`MaximumParallelInvocationsPerClient` is 1), so a session subscription **returns at once**:

| Hub method | Behavior |
| --- | --- |
| `SubscribeSession(Guid sessionId, long? afterSequence)` | Checks that the caller owns the session (tenant claim, owner; the same rule as the sessions controller). Anything else fails with `HubException("Session not found or access denied.")`, for a missing session and for someone else's alike; a connection without a tenant claim fails with `The connection has no tenant claim.`. Joins the group of the session, **then** replays: the **published** messages (`lari.message_kind` = `published`) with `Sequence > afterSequence` (at most 200) as `MessageAppended`, then the active progress snapshot as `MediaJobProgress`. Messages a run wrote are not replayed (the run stream delivers them, and replaying them would show a reply twice). Returns. Joining first means nothing between the replay and the join is lost; the client drops a message it has already shown by id. |
| `UnsubscribeSession(Guid sessionId)` | Leaves the group. Idempotent. |

Group membership ends with the connection. After a reconnect the client calls `SubscribeSession` again with the largest `sequence` it has shown, so the replay covers the gap. The access watcher already aborts the connection of a user who lost access; ownership of a session does not change, so no per-subscription re-check is needed.

### Payloads (small, never bytes)

```jsonc
// client method OnSessionEvent
{ "type": "MessageAppended", "sessionId": "…", "message": {
    "id": "…", "role": "assistant", "content": "…", "createdAt": "…", "sequence": 42,
    "correlationId": "job-1", "mediaParts": [ { "mediaId": "…", "kind": "video", … } ] } }
{ "type": "MediaJobProgress", "sessionId": "…", "progress": {
    "jobId": "job-1", "stage": "lipsync", "percent": 40, "message": "…", "state": "running", "revision": 7, "at": "…" } }
```

A third event tells the screens that already show a conversation that a run started on it, so that a second tab follows it with `SubscribeRun`:

```jsonc
{ "type": "RunStarted", "sessionId": "…", "run": { "runId": "…", "input": "preview of the message" } }
```

It is not stored or replayed; a client that connects later asks `GET /api/lari/sessions/{id}/active-run`.

The `message` has the same shape as one item of `GET …/history`, so the client maps both with one function. A `MessageAppended` event is sent by the relay after the store accepted the message.

### Delivery path

```mermaid
sequenceDiagram
    participant M as Host module
    participant P as ConversationMessagePublisher
    participant S as IChatMessageStore
    participant R as Hub relay (ISessionEventSink)
    participant C as Open chat
    M->>P: AppendAssistantMessageAsync(…, correlationId)
    P->>S: AddIfAbsentAsync (idempotent)
    P->>R: MessageAppended
    R->>C: OnSessionEvent (group of the session)
    M->>P: PublishProgressAsync(…)
    P->>R: MediaJobProgress (after the tracker set the revision)
```

`ISessionEventSink` (Core) is the extension point: the default sink sends to the SignalR group; a host can add one that publishes to a distributed bus. A sink failure is logged and never fails the publisher call (the message is already stored).

## History route

`GET api/lari/sessions/{id}/history` (existing, array answer) now also returns, per message:

- `sequence` (the cursor), `correlationId` (when the message was published) and `mediaParts` (a parsed array of the parts above; a missing or malformed value is left out, never an error). The rest of `Metadata` is **not** exposed.
- An assistant message with no text is kept when it has at least one media part (it would otherwise vanish).

New query parameters, both optional: `after={cursor}` returns only messages with `sequence` greater than the cursor (an integer 0 or more; anything else is 400), `limit` (1 to 200, default 200 when `after` is present; without `after` the route is unchanged, newest 50). A caller that does not own the session gets 404 as before.

## Client (`@lari/web`)

- **`useSessionChannel`** opens its own hub connection (same WebSocket-only settings as the run connection) while a conversation is open, calls `SubscribeSession`, appends `MessageAppended` messages to the timeline through the same history mapping (once per message id), keeps the progress cards, resubscribes after a reconnect with the last `sequence`, retries a failed start three times and closes when the conversation changes. It does not share the run connection: that connection is busy with `SubscribeRun`, and the code of the run path stays untouched. The chat page tells it the highest `sequence` of the history it loaded.
- **Progress card** (`MediaJobProgressCard`): the stage, a progress bar when `percent` is known (an indeterminate one otherwise), the optional message, and the failed and canceled states. A host may pass `onCancel` to request cancellation of a running job; the host owns the cancellation endpoint. In the chat, set `onCancelMediaJob(jobId, sessionId)` in the chat options. Strings are English in `defaultMediaJobLabels` (the stage names `queued`, `intake`, `voice`, `lipsync`, `compose`, `publish`, `deliver` have friendly defaults, an unknown stage is shown as sent) and the host replaces any of them through the `labels` prop or `MediaViewerProvider`.
- **Polling fallback.** A job may be running while a progress card is shown in the `running` state, or until the `pollUntil` time the caller gives (the chat sets it to ten minutes after one of its runs ends: it cannot otherwise know that a module started a job while the channel was down). While a job may be running and the tab is visible, the client calls `history?after={cursor}` every 5 seconds and hands the published messages (those with a `correlationId`) to the screen; it advances the cursor over every message it reads. Polling also runs while the channel is live to cover publications on another replica. Nothing is polled while the tab is hidden; one request is made when it becomes visible again.

The media viewer can request deletion through its access client after the person confirms. It shows the deleted state after a successful response and exposes an optional `onDeleted` callback for hosts.

## Registration

`AddLariRunHub()` registers the in-process pieces with `TryAdd`, so a host that registered its own implementation first keeps it: `IConversationMessagePublisher`, `SessionProgressTracker` and the hub relay sink. A host that composes its own pipeline can call `AddLariConversationPublisher()` (`Lari.AI.Extensions.Web`) for the publisher and the tracker alone, and add its own `ISessionEventSink`.

## Limits and follow-ups

- **Single replica for live delivery.** The relay sends to the SignalR group of the local process and the progress tracker is in memory. With several replicas and no SignalR backplane a subscriber on another replica receives nothing live; the history polling fallback and the reconnect replay still deliver the message. A Redis-backed sink is a follow-up. The tracker is shared when `ISessionProgressStore` is registered: `AddLariRedisDistribution` (or `AddLariRedisSessionProgressStore`) registers a Redis hash per session, the tracker writes every report to it and the hub snapshot reads the jobs of every replica from it (the newer revision of a job wins; a Redis that does not answer leaves each replica with its own view). The tracker stamps each report with the time it was published (`at` on the wire, `MediaJobProgressUpdate.At`), and a client that reconnects to another replica reconciles what that replica replays with the jobs it already shows and marks a job whose reports stopped as stalled after 15 minutes ([frontend guide](../frontend/index.md)); without the shared store, a job only the first replica reported stays unknown to the second until its next report.
- **PostgreSQL** uses the default `AddIfAbsentAsync` / `GetAfterAsync` (correct on one replica; two simultaneous first appends can race to the primary key and one of them throws). An `INSERT … ON CONFLICT DO NOTHING` override is a follow-up.
- Progress is not durable: a restart of the host loses the snapshot; the next update from the module restores it.

## Related documentation

- [User media store](../storage/user-media.md)
- [Frontend guide: media in messages](../frontend/index.md#media-in-messages-mediaviewer)
- [Background tools](background-tools.md) (a result of a background action is not pushed into the run; this port is how a module puts a result into the conversation)
