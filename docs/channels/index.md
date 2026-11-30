← [Documentation home](../README.md)

# Channel packages

The channel family connects the application to people and services through messages. `Lari.AI.Channels` owns provider-neutral messages, conversations, human handoff and pricing contracts. Adapters implement those contracts for one transport and register independently. Each adapter has its own guide; this page holds what they share.

Looking for Facebook, Instagram, TikTok, YouTube, LinkedIn or X publishing? That is [Social](../social/index.md). The difference is explained in [Channels versus Social](../social/channels-versus-social.md).

The packages do not own the application's public HTTP API, screens, credential store or tenant policy. A host decides which adapters to register and where secrets and durable state live.

## Packages

| Package | Function | Registration | Guide |
| --- | --- | --- | --- |
| `Lari.AI.Channels` | Shared channel ports, domain types and the composite outbound sender. | Register implementations from the selected adapters. | This page |
| `Lari.AI.Channels.Email` | Governed outbound email through the SendGrid Mail Send API (module `email`). | `AddEmail(configuration)` | [Email](email.md) |
| `Lari.AI.Channels.Grpc` | Agent execution and endpoint discovery over gRPC (module `grpc`). | `AddGrpcChannel(configuration)` and `MapGrpcChannel()` | [gRPC](grpc.md) |
| `Lari.AI.Channels.WhatsApp` | WhatsApp Cloud API webhooks, inbox processing, outbound messages and status handling (module `whatsapp`). | `AddWhatsApp(configuration)` and `MapWhatsAppWebhooks()` | [WhatsApp](whatsapp.md) |

`Lari.AI.Channels` references only `Lari.AI.Core`; the adapters reference `Lari.AI.Core`, `Lari.AI.Channels` and (for WhatsApp media and stored payloads) `Lari.AI.Storage`. The gRPC adapter references Core only. No Channels project references a Social project. Email and gRPC need no Storage implementation; WhatsApp needs one for media downloads and for the `blob` store mode. The admin modules list shows these modules under the category `Channels`.

## Capability summary

| Adapter | Direction | Content | Account routing | Status lookup | Opt-in live suite |
| --- | --- | --- | --- | --- | --- |
| Email | outbound | text | no | no | yes |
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
| `whatsapp` | [WhatsApp](whatsapp.md) | Graph version, tokens and secrets, ids, handoff, retry, batch, timing, message and size keys, `StoreMode` |

Numeric tuning keys are range-checked when the options are first used: a present but malformed or out-of-range value (for example `MaxMessageCharacters` of Email) fails options validation with a message that names the key and never carries a credential; a key that is absent keeps its default. Each adapter page lists its keys, defaults and ranges. The configuration is host-owned: choose how credentials are rotated. The adapters must not accept an arbitrary endpoint or secret selected by an agent request.

## Tests and external setup

The default Channels test suites use fake provider clients and HTTP handlers (including the shared `FakeHttpMessageHandler` of `Lari.AI.Testing.Http`; see "Testing a provider" in [providers](../providers/index.md)); they do not need provider credentials or send live messages. The WhatsApp and Email adapters have opt-in live contract suites that are skipped unless explicitly enabled and send a real message only with a second confirmation (see the [WhatsApp](../operations/live-provider-tests.md#whatsapp-suite) and [Email](../operations/live-provider-tests.md#email-suite) runbook sections). Before enabling a real adapter, configure the provider application, scopes, callback URLs and account permissions outside this repository. Review provider API versions and message limits when upgrading the adapter.

## Related documentation

[Social packages](../social/index.md), [Channels versus Social](../social/channels-versus-social.md), [Storage and channel integration](../storage/channel-integration.md), [package inventory](../packages/index.md).
