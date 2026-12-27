← [Channels](index.md) · [Documentation home](../README.md)

# Telegram channel

`Lari.AI.Channels.Telegram` uses the official [Bot API](https://core.telegram.org/bots/api) (module `telegram`). It is **off
by default** and serves only the private chat between a person and the bot: text and approval buttons. There is no agent
tool, media, group or channel publication.

## Passos do dono (em português)

1. No Telegram, abra o **@BotFather**, envie `/newbot` e escolha o nome e o usuário do bot (termina em `bot`). Ele devolve o
   token.
2. Guarde o token em um Secret; nunca no Git, em `values.yaml` ou em uma conversa. Variáveis da API:
   `Modules__telegram__Enabled=true`, `Modules__telegram__BotToken` (do Secret) e `Modules__telegram__RouterAgentId` (o
   agente que responde). No Helm, coloque as chaves no Secret indicado por `api.secrets.existingSecret` (ou referencie outro
   Secret em `api.extraEnv`) e reinicie a API (`api.secrets.rolloutNonce`).
3. No bot, toque em **Iniciar**. A API registra `Ignored a Telegram message of the unlinked sender <número>`: esse número é o
   seu id no Telegram.
4. Quem tem a permissão `lari.profiles.manage` vincula o id a um usuário na tela **Telegram** das configurações
   (`/admin/telegram`), ou com `POST /api/admin/channels/sender-links` e o corpo
   `{ "channel": "telegram", "channelAccountId": "<número antes de ':' no token>", "senderId": "<seu id>", "userId": "<usuário>" }`.
5. Envie uma mensagem ao bot.

Sem webhook, o bot usa long polling: não precisa de endereço público, mas funciona com **uma única réplica** da API. Para
várias réplicas, defina `Modules__telegram__WebhookUrl` (`https://<seu-host>/webhooks/telegram`) e
`Modules__telegram__WebhookSecret` (texto aleatório longo, só letras, números, `_` e `-`, também no Secret). A API registra o
webhook no Telegram ao iniciar; você não precisa chamar a Bot API.

## What the host registers

```csharp
services.AddTelegram();
services.AddLariChannelApprovals(options =>
{
    options.Enabled = true;
    options.Tenants = ["default"];
    options.Tools = ["ToolName"];
});

app.MapTelegramWebhook();
```

Approving by reply also needs an `IApprovalPromptRenderer` for every listed tool; without one the bot asks the person to
approve in the console. The other rules are in [Approving by reply](index.md#approving-by-reply).

## Configuration

`Modules:telegram:*`, with `TELEGRAM_*` variables as the fallback; read at start.

| Key | Default | Effect |
| --- | --- | --- |
| `Enabled` | `false` | Turns the channel on. |
| `BotToken` | none (secret) | The BotFather token. Without a valid one the channel stays off. |
| `WebhookUrl` | empty | The `https` webhook address; empty uses long polling. |
| `WebhookSecret` | none (secret) | Required with `WebhookUrl`. |
| `TenantId` | `default` | The organization the bot serves. |
| `RouterAgentId` | empty | The agent that answers; empty, the bot only takes approval replies. |
| `AgentRunTimeoutSeconds` | 60 | Time limit of one run. |
| `PollingTimeoutSeconds` | 25 | Wait of one `getUpdates`, up to 50. |

## Security and limits

- A sender without an active link is ignored without an answer. A run is owned by the sender id, not by the linked user.
- The webhook needs the `X-Telegram-Bot-Api-Secret-Token` header; without a configured webhook it answers 404.
- The token is part of the Bot API path, so the HTTP client writes no request logs or traces.
- Updates are processed one at a time. The webhook queue and the list of seen updates are in memory: a restart can lose
  accepted messages.
- The answer of a run resumed after an approval is not sent back to Telegram yet.
