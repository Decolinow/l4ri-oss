← [Documentation home](../README.md)

# Channel packages

The channel family connects the application to people and services through messages. `Lari.AI.Channels` owns provider-neutral messages, conversations, human handoff and pricing contracts. Adapters implement those contracts for one transport and register independently. Each adapter has its own guide; this page holds what they share.

Looking for Facebook, Instagram, TikTok, YouTube, LinkedIn or X publishing? That is [Social](../social/index.md). The difference is explained in [Channels versus Social](../social/channels-versus-social.md).

The packages do not own the application's public HTTP API, screens, credential store or tenant policy. A host decides which adapters to register and where secrets and durable state live.

## Packages

| Package | Function | Registration | Guide |
| --- | --- | --- | --- |
| `Lari.AI.Channels` | Shared channel ports, domain types and the composite outbound sender. | Register implementations from the selected adapters. | This page |
| `Lari.AI.Channels.Alexa` | Alexa custom skill answered by voice, off by default (module `alexa`). | `AddAlexaSkill()` and `MapAlexaSkill()` | [Alexa](alexa.md) |
| `Lari.AI.Channels.Email` | Governed outbound email through the SendGrid Mail Send API (module `email`). | `AddEmail(configuration)` | [Email](email.md) |
| `Lari.AI.Channels.Grpc` | Agent execution and endpoint discovery over gRPC (module `grpc`). | `AddGrpcChannel(configuration)` and `MapGrpcChannel()` | [gRPC](grpc.md) |
| `Lari.AI.Channels.Telegram` | Telegram Bot API text messages and approval buttons, off by default (module `telegram`). | `AddTelegram()` and `MapTelegramWebhook()` | [Telegram](telegram.md) |
| `Lari.AI.Channels.WhatsApp` | WhatsApp Cloud API webhooks, inbox processing, outbound messages and status handling (module `whatsapp`). | `AddWhatsApp(configuration)` and `MapWhatsAppWebhooks()` | [WhatsApp](whatsapp.md) |

`Lari.AI.Channels` references only `Lari.AI.Core`; the adapters reference `Lari.AI.Core`, `Lari.AI.Channels` and (for WhatsApp media and stored payloads) `Lari.AI.Storage`. The gRPC adapter references Core only. No Channels project references a Social project. Email and gRPC need no Storage implementation; WhatsApp needs one for media downloads and for the `blob` store mode. The admin modules list shows these modules under the category `Channels`.

## Capability summary

| Adapter | Direction | Content | Account routing | Status lookup | Opt-in live suite |
| --- | --- | --- | --- | --- | --- |
| Email | outbound | text | no | no | yes |
| Telegram | inbound and outbound | text, buttons | no | no | no |
| gRPC | request/response and stream | agent runs | n/a (token selects tenant) | n/a | no |
| WhatsApp | inbound and outbound | text, media, templates, buttons | no | delivery status | yes |

"Opt-in live suite" means a contract suite that calls the real provider API with your own credentials; every adapter is otherwise covered by unit tests with fake handlers.

## Composition

Add only the adapters the host uses. For example, an ASP.NET Core host can register WhatsApp and its webhook surface as follows:

```csharp
builder.Services.AddWhatsApp(builder.Configuration);

var app = builder.Build();
app.MapWhatsAppWebhooks();
```

Channel runs (WhatsApp, gRPC) and the web chat endpoint always start with `AgentRunExecutionMode.Model`: text from a person is never read as a tool plan, and a run fails with `model_execution_unavailable` when no chat client resolves.

The host still supplies the agent runtime dependencies and any durable stores. The in-memory stores (the WhatsApp inbox, processed-event and outbox stores in the default `memory` store mode) are useful for development and tests; they are not a durable production queue. WhatsApp has a built-in `blob` store mode; see [Storage and channel integration](../storage/channel-integration.md).

## Configuration and credentials

Adapters read values from `Modules:{module}:{parameter}` and fall back to a `{MODULE}_{PARAMETER}` environment variable (WhatsApp and gRPC use upper snake case for multi-word names, such as `WHATSAPP_HOLD_RETRY_DELAY_SECONDS`). Use environment variables, a secret manager or the host's secure configuration provider for credentials. Never commit API keys, OAuth access tokens, Meta app secrets or WhatsApp verification tokens. Environment-variable form for one nested setting is `Modules__whatsapp__StoreMode=blob`.

| Module | Page | Settings bound from configuration |
| --- | --- | --- |
| `email` | [Email](email.md) | `Provider`, `ApiBaseUrl`, `ApiKey`, `FromAddress`, `FromName`, `DefaultSubject`, `MaxMessageCharacters`, `RequestTimeoutSeconds` |
| `grpc` | [gRPC](grpc.md) | `Enabled`, `ServerName`, `MaxReceiveMessageSize`, `MaxSendMessageSize`, `EnableStreaming`, `ServiceTokens` (list; no environment fallback) |
| `telegram` | [Telegram](telegram.md) | `Enabled`, `BotToken`, `WebhookUrl`, `WebhookSecret`, `TenantId`, `RouterAgentId`, timeouts |
| `whatsapp` | [WhatsApp](whatsapp.md) | Graph version, tokens and secrets, ids, handoff, retry, batch, timing, message and size keys, `StoreMode` |

Numeric tuning keys are range-checked when the options are first used: a present but malformed or out-of-range value (for example `MaxMessageCharacters` of Email) fails options validation with a message that names the key and never carries a credential; a key that is absent keeps its default. Each adapter page lists its keys, defaults and ranges. The configuration is host-owned: choose how credentials are rotated. The adapters must not accept an arbitrary endpoint or secret selected by an agent request.

## Approving by reply

A paused tool call can be approved or rejected by replying on a channel. It is off by default; the [Telegram](telegram.md) adapter is the one that uses it. An adapter calls `ChannelApprovalCoordinator.TryOfferAsync` when a run pauses and `ChannelApprovalReplyHandler.TryHandleAsync` before an inbound message starts a run, and a host registers both with `AddLariChannelApprovals`.

It needs all of these; otherwise the channel keeps asking the person to use the console:

- `Enabled`, the tenant in `Tenants` and the tool in `Tools` (both lists are empty by default);
- an `IApprovalPromptRenderer` for the tool that can show everything the approval does;
- a tool that is neither destructive nor privileged, has no approval statements and does not hide its arguments;
- an active link from the sender to a user, made at `/api/admin/channels/sender-links`, and that user being the requester or holding `lari.runs.manage_all`;
- a configured `IChannelOutboundSender`.

A prompt is decided once, only by that sender, only by a whole-message yes or no (or its button), only while the window is open and only if the arguments are unchanged. Where a second person is required, the requester can reject but not approve. Decisions go through the same path and audit as the console, with the channel, prompt and message ids and never the text. The answer of the resumed run is not sent back to the channel yet.

`GET /api/admin/channels/sender-links` lists the links; `POST` takes `{ channel, channelAccountId, senderId, userId }` (`201`, `400`, `409` when the sender has an active link); `DELETE /{id}` revokes (`204`, `404`).

### A number registered by an administrator

A sender link made by an administrator (on the WhatsApp screen, in **New user**, or with the route above) works at once: the phone sends no
confirmation code. Check the number before saving, because whoever holds a wrong one can talk and approve as that person, within what the number is
allowed to do. A host that sends link notices can tell the person (`ChannelLinkNoticeKind.Registered`). Not yet proven with a real phone.

## Tests and external setup

The default Channels test suites use fake provider clients and HTTP handlers (including the shared `FakeHttpMessageHandler` of `Lari.AI.Testing.Http`; see "Testing a provider" in [providers](../providers/index.md)); they do not need provider credentials or send live messages. The WhatsApp and Email adapters have opt-in live contract suites that are skipped unless explicitly enabled and send a real message only with a second confirmation (see the [WhatsApp](../operations/live-provider-tests.md#whatsapp-suite) and [Email](../operations/live-provider-tests.md#email-suite) runbook sections). Before enabling a real adapter, configure the provider application, scopes, callback URLs and account permissions outside this repository. Review provider API versions and message limits when upgrading the adapter.

## Related documentation

[Social packages](../social/index.md), [Channels versus Social](../social/channels-versus-social.md), [Storage and channel integration](../storage/channel-integration.md), [package inventory](../packages/index.md).
