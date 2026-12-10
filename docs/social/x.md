← [Social](index.md) · [Documentation home](../README.md)

# X

> Social adapter: publishes to a public social network account. It is not a messaging channel; see [Channels versus Social](channels-versus-social.md).

`Lari.AI.Social.X` publishes text posts through the X API v2 and reads a post back. Module id: `x`. It is a publishing adapter only: no inbound events, no media and no deletion. The parent page is [Social packages](index.md).

## Capabilities

- `XContentPublishingAdapter` (`IContentPublishingAdapter`, network `x`) calls `POST /2/tweets` with `{ "text": caption }`. `SupportsAccountRouting` is true when an `ISocialAccountCredentialResolver` is registered.
- `XPublishingStatusAdapter` (`IContentPublishingStatusAdapter`) calls `GET /2/tweets/{id}`: 200 is `Published`, 404 `NotFound`, 401 or 403 `Unknown` (the HTTP status is the `ErrorCode`), anything else `Unknown`. It never returns a permalink.
- Not supported: media (`media_not_supported`, because storage keys cannot be published without an upload bridge), threads, replies, scheduling and deletion. An empty caption fails with `empty_caption`.
- Post length is not checked by the adapter; X's own limit applies and a rejection is surfaced as an HTTP status code.

## Execution flow

The host calls `IContentPublisher` with `PublishableContent` (network `x`). The composite publisher selects the adapter. The client resolves the bearer token (host configuration, or the selected account's credential when the metadata names `socialAccountId`, or the deprecated `channelAccountId`), posts under `RequestTimeoutSeconds` and returns `PublishResult` with the post id. Status reconciliation takes the tenant from `PublishingStatusRequest.TenantId`.

## Registration

```csharp
services.AddX(configuration);
```

Package `Lari.AI.Social.X`; no Storage implementation is needed.

## Configuration

Module `x` (`Modules:x:*`, fallback `X_*`, for example `X_BEARER_TOKEN`).

| Key | Required / default | Secret | Effect |
| --- | --- | --- | --- |
| `ApiBaseUrl` | `https://api.x.com` | no | Base address. |
| `BearerToken` | required unless the account credential resolver supplies one | yes | Sent as `Authorization: Bearer`. |
| `RequestTimeoutSeconds` | 15 | no | Time limit of one API call, 1 to 3600. Environment fallback `X_REQUEST_TIMEOUT_SECONDS`; a malformed or out-of-range value fails options validation. |

## Security, limits and failures

- Every call runs under `RequestTimeoutSeconds` with a linked deadline, reads at most 256 KiB and uses a handler that never follows redirects (`OutboundHttp`).
- A timeout or an ambiguous transport failure of the post request is the non-retryable `x_outcome_unknown` with `ErrorKind` `outcome_unknown` (a blind retry could publish a duplicate; check the account first). X returns the post id only in its answer and has no lookup by a client reference, so the result carries no `ReconciliationId` and says so. A failure to open the connection is a `transport_error`, now retryable because nothing was sent.
- HTTP errors map to the uniform codes (see [Publish failures](index.md#publish-failures-retry-after-and-reconciliation)): `429` is `rate_limited` and retryable, `401` `unauthorized`, `403` `forbidden`, any other 4xx `invalid_request`, and a 5xx `server_error`, which is not retryable because X documents no idempotency and the post may exist. The description keeps the status (`HTTP 429: ...`) and `HttpStatus` holds it. `RetryAfter` is read from `Retry-After` and, when that is absent, from the documented `x-rate-limit-reset` header (Unix seconds); it is `null` when neither is sent.
- A post id returned by X must be 1 to 32 digits, otherwise the publish fails with the non-retryable `invalid_publish_response` (the post may exist). The status adapter refuses a non-numeric id (`invalid_post_id`) before any call and reports a timeout as `request_timeout`.
- Idempotency: a nonblank caller key is required (`missing_idempotency_key`, not retryable, no request sent); no key is derived from the caption, so supply a key that is unique per intended post and identical on every retry. The key is sent as `X-Lari-Idempotency-Key`, a client-defined header; X documents no idempotency key for posting, so the key is local and a lost ledger can post twice. No test or implementation here establishes provider-side deduplication.
- Failure text has the token redacted before truncation. A selected account without an active credential gives `channel_account_not_authorized`; no token gives `provider_not_configured`.

## Limitations

`Lari.AI.Social.X.Tests` use fake HTTP handlers (post, media refusal, outcome-unknown, status mapping). They check adapter key forwarding but do not assert the HTTP idempotency header. The offline tests do not cover what depends on your X account: the API access tier, rate limits, which token type is allowed to post, post length enforcement and how X treats the idempotency header.

### Live tests

The opt-in suite `XLiveContractTests` calls the real X API with your own token and a dedicated test account; see the [runbook](../operations/live-provider-tests.md#x-suite) for variables and the dry run. It is skipped unless `LARI_TEST_LIVE_X=1` and a token are set, publishing steps also need `LARI_TEST_LIVE_X_ALLOW_PUBLIC_POST=1`, and `LARI_TEST_LIVE_X_MAX_ACTIONS` (default 10) caps the provider actions of a run. Nothing that identifies an account, post or URL is written to the output.

| Live test | What it checks | Notes |
| --- | --- | --- |
| `post-read-delete` | Publish one post, read its status, delete it, read it again | Public post for a few seconds; use a test account |
| `same-key-twice` | Two publishes with the same idempotency key: same post, second post or rejection | Records the observed behavior; it is not a deduplication guarantee |
| `different-keys-same-text` | Two publishes of the same text with different keys | Records how X answers the second |
| `bad-token` | Invalid token maps to the uniform error code | Read-only, no post is created |

## Related documentation

[Social packages](index.md), [publishing idempotency and status](index.md#media-publishing), [package inventory](../packages/index.md).
