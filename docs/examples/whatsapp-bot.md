← [Examples](index.md) · [Documentation home](../README.md)

# WhatsApp support bot with human handoff

`Lari.Samples.WhatsAppBot` runs a whole WhatsApp support conversation, including a handoff that silences the agent, without a Meta account, a key or a network. It is for a reader who wants to see how the [WhatsApp adapter](../channels/whatsapp.md) behaves (signed webhook, inbox, debounce, outbox, 24-hour window, delivery statuses, handoff and fallbacks) before wiring a real number.

## What it shows

- A signed webhook: the verification challenge, a `401` for a missing or wrong `X-Hub-Signature-256`, and a stored payload that runs nothing until the worker drains the inbox ([WhatsApp](../channels/whatsapp.md)).
- One message becomes one agent run in `Model` mode; a burst of three messages inside the debounce window becomes one run; a repeated delivery of the same event id runs nothing.
- The reply goes through the outbox and the dispatcher to the Graph API address from `Modules:whatsapp:GraphApiBaseUrl`, which here is a loopback fake.
- Delivery statuses move forward only (`Accepted < Sent < Delivered < Read`), and a late `sent` after `read` changes nothing.
- A reply that comes due outside the 24-hour service window is held; an approved template is sent.
- A handoff command (`atendente`) stops the agent for that conversation, a person answers through `IChannelOutboundSender`, and the sample's hand-back word (`bot`) restores the agent.
- A failing run and a run over the time limit send the configured fallback messages.
- With `Modules:whatsapp:UserQuestionsEnabled`, the agent asks with `ask_user_question`: the options arrive numbered, each preview as a fixed-width block, and the number the customer writes resumes the same run. Asking needs `lari.tools.execute` for the contact's number ([user questions](../runtime/user-questions.md#on-whatsapp)); the sample gives it to the customer of this step, and a contact without it gets the failure message instead.
- Privacy: the test searches every captured log line for message text, the synthetic phone numbers and the three secrets.

## Architecture

```mermaid
flowchart LR
    SIM["WhatsAppSimulator (signed webhooks)"] -->|HTTP| WEB["MapWhatsAppWebhooks (Kestrel, loopback)"]
    WEB --> INBOX["Inbox store"]
    PUMP["Sample pump (inbox worker, dispatcher)"] --> INBOX
    PUMP --> RUN["support-bot run (Lari.Samples.Common scripted model, lookup_faq tool)"]
    RUN --> OUTBOX["Outbox store"]
    PUMP --> OUTBOX
    OUTBOX -->|WhatsAppCloudApiClient| GRAPH["FakeGraphServer (loopback, records requests)"]
    HAND["HandBackObserver and IHumanHandoffService"] --> PUMP
```

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Channels.WhatsApp` (with `Lari.AI.Channels` and `Lari.AI.Storage`) | The webhook, inbox, worker, outbox, window policy, handoff service and Graph client. |
| `Lari.AI.Core`, `Lari.AI.Runtime` | Agents, tools and the in-memory runtime the worker runs. |
| `Lari.AI.Providers.OpenRouter` | The chat client of real mode only. |
| `Lari.Samples.Common` (not a package) | `ScriptedChatClient`, `AddLariSampleHost`, `ManualTimeProvider`, `SampleConsole`. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else. Real mode needs a Meta app, a WhatsApp Business account, a phone number, an approved template, a public HTTPS endpoint and an OpenRouter key.

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.WhatsAppBot
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.WhatsAppBot
```

`--json` prints the report as one JSON object. The timeout step does not wait for wall time: the sample clock has manual timers and the scenario moves it past the run limit while the model call that never answers is waiting.

## Expected output

The exact output is in the [project README](../../Lari/Lari.Samples.WhatsAppBot/README.md#expected-output-offline). The smoke test asserts these stable lines (and that two runs print identical text):

```text
POST without a signature       -> 401
POST with a wrong signature    -> 401
After the window               -> runs: 1, Graph sends: 1
Three messages posted          -> runs: 2, Graph sends: 2
sent (late, after read)  Read
Customer writes 'atendente'    -> active handoffs: 1, runs: 3
Customer writes during handoff -> new runs: 0
Log lines containing message text, a phone number or a secret: 0
```

## How the offline run is built

- **Host.** `AddLariSampleHost` plus `AddWhatsApp(configuration)` and `MapWhatsAppWebhooks()` on a Kestrel server on a free loopback port. Configuration comes only from an in-memory collection (`Modules:whatsapp:*`; the verify token, app secret and access token are random per run). The environment is not read, so no `WHATSAPP_*` variable or `LARI_SAMPLE_*` variable changes an offline run.
- **Graph address.** `Modules:whatsapp:GraphApiBaseUrl` points at `FakeGraphServer` on a second loopback port, and the operator policy is opened for that run only: `Lari:Providers:WhatsApp:AllowedBaseHosts` lists `127.0.0.1` and `AllowInsecureLoopback` is `true` (see [Graph API address policy](../channels/whatsapp.md#graph-api-address-policy)). The adapter's own `WhatsAppCloudApiClient` sends the requests, with its bearer token, to the fake; the fake records the request and never keeps the token. No handler replacement is needed.
- **Worker.** The hosted `WhatsAppChannelWorkerService` is removed from the service collection, and the sample calls `WhatsAppInboxWorker.ProcessInboxAsync` and `WhatsAppOutboxDispatcher.DispatchDueAsync` itself after each step, so the order of events is the same on every run. A real host keeps the hosted worker.
- **Clock.** A `ManualTimeProvider` replaces the adapter's `TimeProvider` (registered last, so it wins). Message timestamps in the simulated webhooks are the simulated time, so the debounce window and the 24-hour window are crossed by advancing the clock, not by waiting. The one real wait is the run timeout, because the library arms its timeout with a timer.
- **Model.** `SupportBotChatClient` wraps `ScriptedChatClient`: it calls the `lookup_faq` tool for horário, entrega or troca (a small Portuguese knowledge base in `data/faq.json`) and repeats the tool answer. A message containing `FALHA` makes the model call throw and `DEMORA` makes it hang until the worker cancels the run.
- **Hand-back.** See the notes below.

## Notes and library findings

- **Loopback is accepted.** The WhatsApp adapter accepts an `http` loopback Graph base address when the operator policy lists the host by exact name and sets `AllowInsecureLoopback`. The sample relies on it and does not replace any handler. A host that does not set the policy keeps the fixed `https://graph.facebook.com/` default.
- **No inbound hand-back command.** Every entry of `HandoffCommands` requests a handoff, and the worker has no inbound command that returns the conversation to the bot; `IHumanHandoffService.ResumeAutomationAsync` is meant for the host's human-agent tool. The sample therefore configures `HandoffCommands` as `atendente,falar com humano` (the default list includes `agente`, which would make `agente` a handoff request, not a hand-back) and adds `HandBackObserver`, an `IChannelActivityObserver` that calls `ResumeAutomationAsync` when the customer writes `bot`. The worker notifies observers before it checks the handoff, so the same message is then answered by the bot. A real product usually resumes from the agent's desk instead.
- **The request log does not carry the verify token.** The web host's `Microsoft.AspNetCore.Hosting.Diagnostics` category logs the full URL at `Information`, and the webhook verification request carries `hub.verify_token` in its query string. `AddWhatsApp` now keeps that category at `Warning`, so the sample needs no filter of its own; the smoke test proves no secret reaches the captured logs. See the [WhatsApp guide](../channels/whatsapp.md#security-limits-and-failures).
- **The adapter composes without a storage capability.** The media downloader depends on `IStorageUsageResolver`; when the host registered none, `AddWhatsApp` registers a default that resolves nothing, so the sample calls only `AddWhatsApp`. Media is then kept as received (best-effort, with a warning) and `StoreMode=blob` fails with a message that says to register `AddLariStorage()` and a storage provider. An earlier build failed on the first worker call without the resolver.
- **Held replies and the window.** The in-memory conversation resolver computes the window from the message timestamp plus 24 hours. The sample reaches an expired window by letting the worker be "down" for 25 simulated hours, which is how a backlog behaves in production; the held entry stays pending (it is re-checked every `HoldRetryDelaySeconds`) and a template enqueued through `IChannelOutboxStore` goes out at once.
- **Out of scope.** A real Meta app, template approval, media download from Meta, a human agent UI and the durable `blob` store mode.

## Real mode

Real mode is code and documentation only here: it has not been run. It starts the webhook host with the hosted worker, the adapter's own `WHATSAPP_*` fallbacks and an OpenRouter chat client. Set `LARI_SAMPLE_MODE=real` and `LARI_SAMPLE_CONFIRM_COST=1`, and these variables (no defaults, never printed): `WHATSAPP_VERIFY_TOKEN`, `WHATSAPP_APP_SECRET`, `WHATSAPP_ACCESS_TOKEN`, `WHATSAPP_PHONE_NUMBER_ID`, `OPENROUTER_API_KEY`, `OPENROUTER_MODEL`, `LARI_SAMPLE_WHATSAPP_LISTEN`. Enter each secret with the secure prompt of [live provider tests](../operations/live-provider-tests.md), in that terminal only, never on a command line or in a file. Customer messages go to the model provider and replies to WhatsApp, which Meta bills. Do not send the traffic of a production number through a tunnel.

## Extension points

- Replace `FaqTools` with your own tools, or a retrieval tool from the [RAG](../rag/index.md) guide.
- Replace `InMemoryChannelConversationResolver` and `InMemoryHumanHandoffService` with durable implementations, and use `StoreMode=blob` for the inbox, processed events and outbox.
- Add an `IChannelActivityObserver` for audit or analytics; it receives inbound and outbound activity.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| Start-up fails with a Graph address validation message | The address must pass the operator policy: list the host in `Lari:Providers:WhatsApp:AllowedBaseHosts` and, for `http` loopback, set `AllowInsecureLoopback`. |
| A message stays in the inbox and no run starts | `RouterAgentId` is not set, or the message is still inside `DebounceWindowSeconds`. |
| A free-text reply never leaves | The conversation's 24-hour window is closed; send an approved template or wait for the customer to write again. |
| `No storage is configured for usage 'channel-store'` (or `channel-media`) | `StoreMode=blob` (or media download) needs a storage capability: register `AddLariStorage()` and a storage provider. |

## Related documentation

[WhatsApp channel](../channels/whatsapp.md), [Channel packages](../channels/index.md), [sample template](sample-template.md), [Observability: redaction](../observability/index.md#redaction).
