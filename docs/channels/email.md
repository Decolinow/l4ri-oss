← [Channels](index.md) · [Documentation home](../README.md)

# Email channel

`Lari.AI.Channels.Email` sends governed outbound email through the SendGrid v3 Mail Send API. Module id: `email`. It is outbound only: there is no inbound mail, delivery webhook, attachment or status lookup. The host owns the verified sender, any approval policy and the tenant-to-sender mapping. The parent page is [Channel packages](index.md).

## Capabilities

- Registers an `IChannelOutboundAdapter` (`EmailChannelOutboundSender`) for the `email` channel. `AddEmail` also registers `IChannelOutboundSender`: the adapter itself when it is the only one, otherwise a `CompositeChannelOutboundSender`.
- The recipient is `OutboundChannelMessage.ExternalConversationId`, parsed as a mail address. The body is the message text, sent as `text/plain`. The subject is always `DefaultSubject`: a message cannot carry its own subject.
- Not supported: HTML bodies, attachments, cc/bcc, templates, several recipients, inbound mail and delivery status.
- Failure codes returned by the adapter: `unsupported_channel`, `invalid_recipient`, `empty_message`, `message_too_large`, `provider_not_supported` (when `Provider` is not `sendgrid`), `provider_not_configured` (no `ApiKey` or `FromAddress`), `transport_error`, and the HTTP status code of a rejected request.

## Execution flow

```mermaid
sequenceDiagram
    participant H as Host
    participant S as EmailChannelOutboundSender
    participant C as SendGridEmailProviderClient
    participant P as SendGrid
    H->>S: SendAsync(OutboundChannelMessage)
    S->>S: validate recipient, text, length
    S->>C: SendAsync(message, idempotency key)
    C->>P: POST /v3/mail/send (Bearer ApiKey, X-Idempotency-Key)
    P-->>C: 2xx + X-Message-Id, or an error body
    C-->>H: OutboundSendResult
```

The sender validates the recipient, a non-empty body and `MaxMessageCharacters` before any call. It requires an explicit, nonblank `OutboundChannelMessage.IdempotencyKey` and refuses a send without one with the non-retryable `missing_idempotency_key` (checked after `unsupported_channel`, the recipient, body and length checks, and before any provider call); no key is derived from the text. Pass a key that is unique per intended message and identical on every retry. The client sends the key in `X-Idempotency-Key`. A successful result carries the `X-Message-Id` response header, or no id (`ExternalMessageId` is `null`, unknown) when SendGrid returns none; the idempotency key is never reported as the provider id.

## Registration

```csharp
services.AddEmail(configuration);
```

Package `Lari.AI.Channels.Email`. It references `Lari.AI.Channels` and Core only; no Storage implementation is needed.

## Configuration

Module `email` (`Modules:email:*`, fallback `EMAIL_*`, for example `EMAIL_API_KEY`). Environment form: `Modules__email__FromAddress`.

| Key | Required / default | Secret | Effect |
| --- | --- | --- | --- |
| `Provider` | `sendgrid` | no | Only `sendgrid` is accepted. |
| `ApiBaseUrl` | `https://api.sendgrid.com` | no | Base address of the HTTP client. |
| `ApiKey` | required | yes | Sent as a bearer token. |
| `FromAddress` | required | no | Verified sender address. |
| `FromName` | `LARI` | no | Display name. |
| `DefaultSubject` | `A message from LARI` | no | Subject of every message. |
| `MaxMessageCharacters` | 4000 | no | Longest message text the sender accepts (1 to 100,000); a longer text is refused with `message_too_large`. Environment fallback `EMAIL_MAX_MESSAGE_CHARACTERS`. A malformed or out-of-range value fails options validation and the message names the key. |
| `RequestTimeoutSeconds` | 15 | no | Time limit of one provider send, 1 to 3600. Environment fallback `EMAIL_REQUEST_TIMEOUT_SECONDS`. |

Keep `ApiKey` in a secret manager. All keys are operator-owned.

## Password links by e-mail

Set `Modules:email:ConsolePublicUrl` (fallback `EMAIL_CONSOLE_PUBLIC_URL`) to the public `http` or `https` address of the console, with `ApiKey` and `FromAddress` configured. This one setting turns on two things:

- **Invite by e-mail.** After creating a set-password link for a user, an administrator with `lari.profiles.manage` can send it to the account's own address instead of copying it (`POST api/admin/users/{userId}/password-reset/email`; `409 mail_not_configured`, `502 mail_failed`).
- **Self-service password recovery.** The same notifier lets a person ask for their own link from the sign-in page.

Without it, the administrator copies the link and no recovery e-mail is sent. The link is `<console>/reset-password#tenant=…&token=…`, works once and, when issued by an administrator, expires after 24 hours. The token is in the fragment, which no server receives.

## Security, limits and failures

- The adapter does not choose the sender or provider from request data; the endpoint comes from configuration only.
- Failure codes before any provider call: `unsupported_channel`, `invalid_recipient`, `empty_message`, `message_too_large` and `missing_idempotency_key`.
- Every send goes through `OutboundHttp`: a linked deadline (`RequestTimeoutSeconds`, default 15 s), a response read bounded to 256 KiB (`response_too_large`, not retryable) and a handler that never follows redirects (a 3xx answer is a failure whose code is the HTTP status). Failure text is redacted of the API key and cut to 1,000 characters.
- A timeout or a transport failure after a connection existed returns `email_outcome_unknown` (not retryable: the provider may have accepted the mail); a failure before any connection existed (name resolution, refused connection, TLS handshake) returns `transport_error` and may be retried. The implementation and tests establish that the idempotency header is sent, not that SendGrid deduplicates it.

## Limitations

Unit tests in `Lari.AI.Channels.Email.Tests` use a fake provider client and a fake HTTP handler (request shape, header, validation, failures). The offline tests do not cover what depends on your SendGrid account: deduplication by `X-Idempotency-Key`, sender verification and bounce handling.

### Live tests

The opt-in suite `EmailLiveContractTests` calls the real SendGrid API with your own key and mailbox; see the [runbook](../operations/live-provider-tests.md#email-suite). It is skipped unless `LARI_TEST_LIVE_EMAIL=1` and a key are set, steps that can send need `LARI_TEST_LIVE_EMAIL_ALLOW_SEND=1`, and `LARI_TEST_LIVE_EMAIL_MAX_ACTIONS` (default 6) caps the provider actions of a run.

| Live test | What it checks | Notes |
| --- | --- | --- |
| `send-one` | One mail is accepted (HTTP 202 with a message id header) and arrives | Sends a real mail to your mailbox |
| `same-key-twice` | Two sends with the same `X-Idempotency-Key`; count the mails that arrive | SendGrid is not expected to deduplicate |
| `unverified-sender` | A sender that is not verified maps to a 4xx code | Expected to be refused |
| `bad-key` | Invalid key maps to 401 and the key is never printed | Read-only |

## Related documentation

[Channel packages](index.md), [package inventory](../packages/index.md).
