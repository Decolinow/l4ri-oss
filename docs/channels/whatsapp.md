← [Channels](index.md) · [Documentation home](../README.md)

# WhatsApp channel

`Lari.AI.Channels.WhatsApp` connects an agent to the WhatsApp Business Cloud API: a signed webhook, a durable-capable inbox, a background worker that runs the agent, and an outbox that delivers replies and tracks delivery status. Module id: `whatsapp`. It is the only conversational (two-way) adapter in the channel family besides gRPC. The host owns the Meta app, the phone-number-to-tenant mapping, the agent runtime, human-agent tooling and durable stores. The parent page is [Channel packages](index.md).

## Capabilities

- **Webhook.** `MapWhatsAppWebhooks()` maps `GET` (subscription verification) and `POST` (receive) at `/webhooks/whatsapp`; an optional `pathPrefix` argument changes the path. Both are anonymous: the verify token and the HMAC signature are the credentials.
- **Inbound normalization.** Text, audio, image, document, video, sticker, location, contacts, interactive, reaction and button messages become `InboundChannelMessage` records; delivery statuses (`sent`, `delivered`, `read`, `played`, `failed`, with errors and pricing) become `ChannelStatusUpdate` records. A tapped button or list row arrives as `ReplyId` and `Text`; the business-scoped user id arrives as `SenderUserId` and identifies the sender when the phone number is missing. Media up to `MaxMediaSizeBytes` is downloaded into the tenant's `channel-media` storage; larger files keep their transport `media_id` and are skipped.
- **Agent execution.** The worker runs `RouterAgentId` for each conversation with `AgentRunExecutionMode.Model`: text from a person is never read as a tool plan, and a run fails with `model_execution_unavailable` when no chat client resolves. A burst of messages inside `DebounceWindowSeconds` triggers one run. A run that exceeds `AgentRunTimeoutSeconds`, fails, or needs approval produces the configured fallback message.
- **Human handoff.** A whole inbound message equal to one of `HandoffCommands` (case- and whitespace-insensitive) requests a handoff and a conversation with an active handoff does not run the agent. The default `IHumanHandoffService` is in memory.
- **Outbound.** `WhatsAppChannelOutboundSender` (`IChannelOutboundAdapter`, channel `whatsapp`) sends interactive reply buttons, a list or a link button (checked against Meta's limits before the call), an approved template (`TemplateName`, language from the message or `DefaultTemplateLanguage`), the first attachment by media id (caption for image, document and video), or text (split at paragraph or word boundaries into parts of at most 4,000 characters). A message with none of these fails.
- **Service window.** An outbox entry is delivered only while the conversation's 24-hour window is open or when it carries a template name; otherwise it is held and re-checked every `HoldRetryDelaySeconds`. The spend meter also holds every paid message outside the window, templates included, so only a template priced at zero goes out then. Template content must be approved in Meta; the package does not manage templates.
- **Delivery status.** `Accepted < Sent < Delivered < Read` is monotonic; `Failed` and `DeadLetter` are terminal for a delivery report: a failure a status webhook reports for an accepted message is never sent again (the first copy may still arrive). A `Failed` entry that has a retry time is a send attempt that the dispatcher retries after its backoff. A late confirmation never downgrades an entry.

## Execution flow

```mermaid
sequenceDiagram
    participant M as Meta
    participant W as Webhook endpoint
    participant I as Inbox store
    participant K as Inbox worker
    participant A as Agent runtime
    participant O as Outbox store
    participant D as Outbox dispatcher
    M->>W: POST /webhooks/whatsapp (X-Hub-Signature-256)
    W->>W: size gate, signature check
    W->>I: store signed payload, return 200
    K->>I: read batch
    K->>K: normalize, resolve conversation, debounce
    K->>A: run RouterAgentId (Model mode)
    A-->>K: output
    K->>O: enqueue reply
    D->>O: next eligible entry (24-hour window)
    D->>M: Graph API send
    M-->>W: status webhook -> outbox transition
```

`POST` applies the payload-size limit before buffering the body (413 when exceeded, by declared length and while reading), validates `X-Hub-Signature-256` (HMAC-SHA256 with the app secret, constant-time comparison; 401 when invalid), stores the signed event in the inbox and returns 200 without running an agent; a store failure returns 503. `GET` answers the challenge only when `hub.mode` is `subscribe` and `hub.verify_token` matches `VerifyToken`; otherwise 401. Background processing handles normalization, conversation resolution, agent execution, status updates and outbound delivery. A failed inbox payload is retried up to `InboxMaxAttempts`; a transient outbound failure classified as retryable by the sender (for example HTTP 429 or 5xx) is rescheduled up to `MaxOutboxAttempts`, then the entry is dead-lettered. A terminal rejection, or an unclassified exception whose outcome is ambiguous, dead-letters the entry immediately so the message is never sent twice.

## Registration

```csharp
builder.Services.AddWhatsApp(builder.Configuration);

var app = builder.Build();
app.MapWhatsAppWebhooks();
```

Package `Lari.AI.Channels.WhatsApp`; it references Core and Storage. The host supplies the agent runtime dependencies. `AddWhatsApp` also registers a hosted worker (`WhatsAppChannelWorkerService`) that drains the inbox and the outbox.

## Configuration

Module `whatsapp` (`Modules:whatsapp:*`, fallback `WHATSAPP_*`: the environment name is the key in upper snake case, for example `WHATSAPP_HOLD_RETRY_DELAY_SECONDS`). Keep the three secrets separate.

| Key | Default | Secret | Effect |
| --- | --- | --- | --- |
| `GraphApiVersion` | `v27.0` | no | Graph API version segment, `v27.0` or `27.0`. It is placed in the request path, so any other value (for example `v23.0/../x`, `v23.0?x=1`, `23` or an empty value) makes a send or a media lookup fail with `InvalidOperationException` before any request is sent; the value is not echoed. |
| `GraphApiBaseUrl` | `https://graph.facebook.com/` | no | Graph API base address (fallback `WHATSAPP_GRAPH_API_BASE_URL`). A proxy, regional endpoint or local fake goes here. It must pass the endpoint policy below; a trailing `/` is added when missing. |
| `RequestTimeoutSeconds` | 15 | no | Timeout of one Graph API request (fallback `WHATSAPP_REQUEST_TIMEOUT_SECONDS`), 1 to 300 seconds; raise it for large media. A value outside the range fails start-up validation. |
| `VerifyToken` | none (required) | yes | Echoed during webhook verification; chosen by the host. |
| `AppSecret` | none (required) | yes | Meta app secret for `X-Hub-Signature-256`. |
| `AccessToken` | none (required) | yes | Graph API token for sends and media. |
| `WabaId` | none | no | WhatsApp Business Account id. |
| `PhoneNumberId` | none | no | Business phone number used for sends. |
| `RouterAgentId` | none | no | Agent the worker runs. Unset: a linked sender gets the tenant's default agent (the configured one, else the built-in assistant); any other sender gets the failure message and the worker logs why. |
| `TenantId` | `default` | no | Tenant the default in-memory conversation resolver assigns. Replace the resolver for real per-number mapping. |
| `HandoffCommands` | `agente,atendente,falar com humano` | no | Comma-separated handoff commands. |
| `MaxOutboxAttempts` | 5 | no | Delivery attempts before dead-lettering. |
| `InboxMaxAttempts` | 3 | no | Attempts for a failed inbox payload. |
| `InboxBatchSize`, `OutboxBatchSize` | 10, 10 | no | Items per worker cycle. |
| `HoldRetryDelaySeconds` | 900 | no | Re-check interval for entries outside the window. |
| `WorkerPollingIntervalSeconds` | 5 | no | Idle interval between worker cycles. |
| `DebounceWindowSeconds` | 2 | no | Per-conversation aggregation window. |
| `AgentRunTimeoutSeconds` | 30 | no | Ceiling for one agent run. |
| `AgentTimeoutMessage`, `AgentFailureMessage`, `ApprovalRequiredMessage` | Portuguese fallback texts | no | Messages sent when a run times out, fails or needs approval. Change them for other languages. |
| `UserQuestionsEnabled` | `false` | no | Lets the agent ask the contact a question with numbered options; see [Asking the user](../runtime/user-questions.md#on-whatsapp). |
| `UserQuestionChoiceHint`, `UserQuestionMultiChoiceHint`, `UserQuestionLinesHint` | Portuguese texts | no | Closing line of a question sent to the contact. |
| `MaxInboundPayloadBytes` | 4194304 | no | Largest webhook body; larger gets 413. |
| `DefaultTemplateLanguage` | `pt_BR` | no | Template language when the message has none. |
| `MaxMediaSizeBytes` | 104857600 (100 MiB) | no | Largest inbound media file downloaded. |
| `ConsoleBaseUrl` | empty | no | Public address of the console, put before a console path that an answer links to; empty or a loopback address, the answer only names the place in the console menu. Applies to every text sent. |
| `StoreMode` | `memory` | no | `memory` or `blob`, see below. |

### Graph API address policy

`GraphApiBaseUrl` is checked with the shared provider endpoint policy (`ProviderEndpointPolicy`, see [Security](../security/index.md)) against the operator keys under `Lari:Providers:WhatsApp` in host configuration:

| Key | Default | Effect |
| --- | --- | --- |
| `AllowedBaseHosts` | `graph.facebook.com` | Hosts the base address may use (exact name or subdomain, https only, no user info, query or fragment). List a proxy or regional host here. |
| `AllowInsecureLoopback` | `false` | Same rule as `Lari:Providers:Anthropic:AllowInsecureLoopback`: an `http` base address is accepted for a loopback host (`localhost`, `*.localhost`, `127.0.0.0/8`, `::1`) only when that host is also listed by its exact name in `AllowedBaseHosts`. Intended for local fakes and tests. |

A rejected address fails start-up validation (`ValidateOnStart`) and fails creation of the typed client with a message that names the host and never the access token, so the token is never sent to a host the policy rejects. With no setting the client uses `https://graph.facebook.com/` and a 15 second timeout, exactly as before. The policy covers the base address; the temporary media download URL that Meta returns is requested as given, as before.

```json
{
  "Lari": { "Providers": { "WhatsApp": { "AllowedBaseHosts": ["graph.facebook.com", "127.0.0.1"], "AllowInsecureLoopback": true } } },
  "Modules": { "whatsapp": { "GraphApiBaseUrl": "http://127.0.0.1:5099/", "RequestTimeoutSeconds": 30 } }
}
```

## Security, limits and failures

- Verification and signature checks use constant-time comparison. The signature is checked against the exact received bytes before any parsing.
- **Storage capability is optional in memory mode.** `AddWhatsApp` registers a default `IStorageUsageResolver` (with `TryAdd`) that resolves nothing when the host registered none, so `memory` mode composes without `AddLariStorage()`. Inbound media is then kept as received and a warning is logged, and `StoreMode=blob` fails with "No storage is configured for usage ...". A host that registers its own resolver (before or after `AddWhatsApp`) keeps it unchanged.
- **Stores.** With `StoreMode=memory` (default) the inbox, processed-event store, outbox, conversation resolver and handoff service are process-local: use them for development and tests only. With `StoreMode=blob` the inbox, processed-event store and outbox persist as objects through `IStorageUsageResolver` (usage `channel-store`, tenant `Modules:whatsapp:TenantId`), and an hourly sweep removes read outbox entries older than 30 days. The blob mode does not make the conversation resolver or handoff service durable, and the mode is read once at registration. Before running several replicas or relying on recovery after restart, use `blob` or replace the stores, and replace the in-memory resolver and handoff service.
- Do not log message text or media. Redaction of logs is the host's job; see [Observability](../observability/index.md#redaction).
- **The verify token stays out of the request log.** Meta sends the verify token in the query string (`hub.verify_token`), and the ASP.NET Core request log (`Microsoft.AspNetCore.Hosting.Diagnostics`, "Request starting ...") writes the full URL at `Information`, before any middleware can change it. `AddWhatsApp` therefore sets that one category to `Warning` through the logging filter rules, for the whole host. A host that wants the request log back adds its own `AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", ...)` after `AddWhatsApp`, and then owns the risk. A host that logs through the Lari.AI redacting Serilog pipeline is covered too: the default `query-secret` rule masks `hub.verify_token` and any query key that ends in `_token`, `_signature`, `_secret` or `_password` after a separator.
- `WhatsAppSenderGate` limits each linked number to 20 messages a minute and 300 a day by default, changeable on the console. A number answered as public has no per-sender limit; Meta's own limits and 24-hour window rules apply.

## Limitations

To try the channel without a Meta account, use the [WhatsApp simulator](whatsapp-simulator.md).

The [WhatsApp support bot example](../examples/whatsapp-bot.md) runs the whole conversation (signed webhooks, debounce, outbox, window, statuses, handoff, fallbacks) offline against a loopback fake of the Graph API; it does not call Meta.

`Lari.AI.Channels.WhatsApp.Tests` cover the webhook endpoints, signature validation, normalizer, worker, outbox transitions, the stores and the Cloud API client against fake handlers. The offline tests do not cover what depends on your Meta app: webhook subscription, template approval, the real message and status payload variants, media download from Meta's CDN and the behavior of the Blob stores under concurrent replicas.

### Live tests

The opt-in suite `WhatsAppLiveContractTests` calls the real Graph API with your own token and a WhatsApp Business test number; see the [runbook](../operations/live-provider-tests.md#whatsapp-suite). It is skipped unless `LARI_TEST_LIVE_WHATSAPP=1` and a token are set, steps that send need `LARI_TEST_LIVE_WHATSAPP_ALLOW_SEND=1` (messages go only to a recipient you name), and `LARI_TEST_LIVE_WHATSAPP_MAX_ACTIONS` (default 6) caps the provider actions of a run. Phone numbers and ids are never written to the output.

| Live test | What it checks | Notes |
| --- | --- | --- |
| `template-send` | One approved template message is delivered | Sends a real message to your phone |
| `text-send` | A text inside the service window, or the policy error Meta returns outside it (status, code, subcode) | Open the window by replying to the template from the phone |
| `media-resolve` | Resolve a media id and download it within the size limit; records the CDN host | Needs a media id from an inbound message |
| `bad-token` | Invalid token maps to the uniform error code | Read-only |

### Manual webhook check

The webhook path needs a public HTTPS URL and a Meta subscription, so it is a manual procedure and not an automated step of the live suite. Run it with a test number, and never send the real traffic of a production number through a tunnel.

1. Run a host that calls `MapWhatsAppWebhooks()` locally, with `Modules:whatsapp:VerifyToken` and `Modules:whatsapp:AppSecret` set from your own values (never from a document).
2. Expose the local host through a tunnel that you control and use its HTTPS URL as the callback URL of the app's WhatsApp webhook configuration, with your own verify token; confirm that the verification request (`GET`) succeeds.
3. Subscribe the app to the `messages` field of the test account, send one text message from your phone to the test number, and send one message from the test number to your phone with the live suite (`template-send`) so that a status event is produced.
4. Save the body of one inbound message event and one status event, scrub every phone number, name, id, message id and token (replace them with placeholders), and compare their shapes with what `WhatsAppInboundNormalizer` and `WhatsAppStatusProcessor` handle.
5. A payload variant that neither handles needs a fixture test under `Lari.AI.Channels.WhatsApp.Tests` together with the code change.

## Related documentation

[Channel packages](index.md), [package inventory](../packages/index.md), [Storage and channel integration](../storage/channel-integration.md).
