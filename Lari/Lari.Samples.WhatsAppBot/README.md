# Lari.Samples.WhatsAppBot

A support bot on the WhatsApp Business Cloud API adapter, with a human handoff, that runs end to end with no Meta account, no key and no network. A simulator plays Meta (signed webhooks, delivery statuses), a loopback fake plays the Graph API, and a scripted model plays the agent. The full guide is [docs/examples/whatsapp-bot.md](../../docs/examples/whatsapp-bot.md).

## Architecture

```mermaid
sequenceDiagram
    participant S as WhatsAppSimulator (signed webhooks)
    participant W as MapWhatsAppWebhooks
    participant I as Inbox store
    participant K as Inbox worker (pumped by the sample)
    participant A as support-bot run
    participant O as Outbox and dispatcher
    participant F as FakeGraphServer (loopback)
    S->>W: POST message (X-Hub-Signature-256)
    W->>I: store, 200
    K->>I: read batch, debounce
    K->>A: run (Model mode)
    A-->>K: answer
    K->>O: enqueue
    O->>F: send (inside the 24h window, or a template)
    S->>W: POST status delivered
    S->>W: POST "atendente"
    K->>K: handoff: agent not run
```

## Packages used

`Lari.AI.Channels.WhatsApp` (and `Lari.AI.Channels`, `Lari.AI.Storage`), `Lari.AI.Core`, `Lari.AI.Runtime`, `Lari.AI.Providers.OpenRouter` (real mode only), and the shared `Lari.Samples.Common` (scripted chat client, host composition, manual clock, console helper).

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else. Real mode needs a Meta app, a WhatsApp Business account, a phone number, an approved template, a public HTTPS endpoint for the webhook and an OpenRouter key (see Real mode).

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.WhatsAppBot
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.WhatsAppBot
```

`--json` prints one JSON object (the report) instead of the text.

## Expected output (offline)

````text
LARI sample: WhatsApp support bot with human handoff
Mode: offline

== Step 1: Webhook verification and signatures
GET with the verify token      -> 200 (echoes the challenge: challenge-1234)
GET with a wrong token         -> 401
POST without a signature       -> 401
POST with a wrong signature    -> 401
Runs: 0, Graph sends: 0 (nothing ran)

== Step 2: One signed message becomes one run and one reply
POST signed message            -> 200
Inside the debounce window     -> runs: 0 (the worker waits for the burst to end)
After the window               -> runs: 1, Graph sends: 1
Reply: Nosso atendimento funciona de segunda a sexta, das 9h às 18h.

== Step 3: A repeated delivery of the same event runs nothing
POST same event id again       -> 200, runs: 1, Graph sends: 1

== Step 4: A burst of three messages becomes one run
Three messages posted          -> runs: 2, Graph sends: 2
Reply: O prazo de entrega é de 5 a 8 dias úteis após a confirmação do pagamento.

== Step 5: Delivery statuses only move forward
Webhook status           Outbox status
-----------------------  -------------
sent                     Sent
delivered                Delivered
read                     Read
sent (late, after read)  Read

== Step 6: Outside the 24-hour window free text and a paid template are held
Reply to the customer          -> Pending (held until 2026-01-02 01:15Z), Graph sends: 0 new
Approved template enqueued     -> paid, so it waits too: 0 Graph sends, the free text is still held

== Step 7: Handoff: the agent stops answering, a person replies, the customer hands back
Customer writes 'atendente'    -> active handoffs: 1, runs: 3
Customer writes during handoff -> new runs: 0
Human reply via IChannelOutboundSender  -> success: True, sent as 'text'
Customer writes 'bot' and asks -> active handoffs: 0, new runs: 2
Reply: Você pode pedir a troca em até 7 dias após o recebimento, com a embalagem original.

== Step 8: A failing run and a timeout send the configured fallbacks
Failing run                    -> Não consegui processar sua solicitação no momento. Por favor, tente novamente.
Run over the 1 s limit           -> O agente não respondeu a tempo. Por favor, tente novamente em instantes.

== Step 9: Where the requests went and what was logged
Graph requests: 7, all to the loopback fake (1 host), path shape 1 distinct
Every request carried a bearer token: True (the token itself is never recorded)
Log lines containing message text, a phone number or a secret: 0

== Step 10: The agent asks a question and the customer answers with a number
Como você prefere receber o reembolso?
1) Cartão
```
Prazo: até 2 faturas
```
2) Vale-compra
```
Prazo: na hora
```

Responda com o número da opção ou escreva sua resposta.
Customer writes '2'            -> Certo, vou registrar o reembolso em vale-compra.
````

The timeout step does not wait for wall time: the sample clock has manual timers, and the scenario moves it past the run limit once the model call that never answers is waiting, so the run is fast and takes the same steps on a slow machine. The secrets (verify token, app secret, access token) are random per run and never printed.

## Real mode

Opt in with `LARI_SAMPLE_MODE=real` and `LARI_SAMPLE_CONFIRM_COST=1`. Real mode starts only the webhook host (no simulator, no fake Graph API) and reads these variables, none of which has a default and none of which is ever printed: `WHATSAPP_VERIFY_TOKEN`, `WHATSAPP_APP_SECRET`, `WHATSAPP_ACCESS_TOKEN`, `WHATSAPP_PHONE_NUMBER_ID`, `OPENROUTER_API_KEY`, `OPENROUTER_MODEL` and `LARI_SAMPLE_WHATSAPP_LISTEN` (the URL to listen on; expose it over HTTPS yourself and register it as the app's callback URL). Enter each secret with the secure prompt pattern of [live provider tests](../../docs/operations/live-provider-tests.md) (`Read-Host -AsSecureString`, copied into the variable for that terminal only), never on a command line and never in a file.

Cost and data handling: every customer message is sent to the model provider, replies are sent to WhatsApp, and Meta bills conversations. Real mode has not been run: webhook subscription, template approval and media download are unverified for the adapter (see the guide).

## How to extend

Replace `FaqTools` with your own tools or a retrieval tool, add `Modules:whatsapp:*` options, replace the in-memory conversation resolver and handoff service, and switch `StoreMode` to `blob` for durable stores. Keep the hosted worker in a real host; the sample calls its two steps itself so the output is the same every time.
