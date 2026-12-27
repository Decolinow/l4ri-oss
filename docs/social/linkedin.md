← [Social](index.md) · [Documentation home](../README.md)

# LinkedIn

> Social adapter: publishes to a public social network account. It is not a messaging channel; see [Channels versus Social](channels-versus-social.md).

`Lari.AI.Social.LinkedIn` publishes text posts, with at most one image, through the LinkedIn UGC Posts API and reads a post back. Module id: `linkedin`. It is a publishing adapter only: no inbound events, video, documents or deletion. The parent page is [Social packages](index.md).

## Capabilities

- `LinkedInContentPublishingAdapter` (`IContentPublishingAdapter`, network `linkedin`) calls `POST /v2/ugcPosts` with a `PUBLISHED` text share (`shareMediaCategory: NONE`) and `PUBLIC` member-network visibility. The post id is the `x-restli-id` response header; when LinkedIn returns none, the idempotency key is returned as the id (so the status adapter will refuse it as `invalid_post_id`).
- `LinkedInPublishingStatusAdapter` calls `GET /v2/ugcPosts/{urn}`: 200 is `Published`, 404 `NotFound`, 401 or 403 `Unknown` (the HTTP status is the `ErrorCode`), anything else `Unknown`. No permalink is returned.
- `SupportsAccountRouting` is true when an `ISocialAccountCredentialResolver` is registered; the selected account supplies the access token and, unless the metadata gives `externalAccountId`, the author URN.
- One image: the adapter reads it from the tenant's `social-media` storage, registers an upload (`POST /v2/assets?action=registerUpload`), sends the bytes and publishes with `shareMediaCategory: IMAGE`. JPEG, PNG or GIF by content, up to 8 MB (`unsupported_media_type`, `image_too_large`); the alternative text is the `linkedin.alt_text` metadata entry. A failure before the post request publishes nothing and is retryable when transport or 5xx. Without a registered storage a post with media stays `media_not_supported`.
- Not supported: video, documents, several files (`invalid_asset`), link cards, reshares, scheduling, visibility other than public, and deletion. An empty caption fails with `empty_caption`.

## Execution flow

The host calls `IContentPublisher` with `PublishableContent` (network `linkedin`). The client resolves the token and author, posts under `RequestTimeoutSeconds` and returns `PublishResult`. Status reconciliation takes the tenant from `PublishingStatusRequest.TenantId`.

## Registration

```csharp
services.AddLinkedIn(configuration);
```

Package `Lari.AI.Social.LinkedIn`; an image needs a `Lari.AI.Storage` implementation, text does not.

## Configuration

Module `linkedin` (`Modules:linkedin:*`, fallback `LINKEDIN_*`).

| Key | Required / default | Secret | Effect |
| --- | --- | --- | --- |
| `ApiBaseUrl` | `https://api.linkedin.com` | no | Base address. |
| `ApiVersion` | `202401` | no | Sent as the `LinkedIn-Version` header in the form `YYYYMM` (the console validates it; the module sends the value unchanged) (the UGC endpoint also gets `X-Restli-Protocol-Version: 2.0.0`). |
| `AccessToken` | required unless an account credential supplies one | yes | OAuth access token, sent as a bearer token. |
| `AuthorUrn` | required unless an account supplies one | no | Organization or person URN that owns the post. |
| `RequestTimeoutSeconds` | 15 | no | Time limit of one API call, 1 to 3600. Environment fallback `LINKEDIN_REQUEST_TIMEOUT_SECONDS`; a malformed or out-of-range value fails options validation. |

## Security, limits and failures

- Every call runs under `RequestTimeoutSeconds` with a linked deadline, reads at most 256 KiB and never follows redirects (`OutboundHttp`).
- A timeout or an ambiguous transport failure of the post request is the non-retryable `linkedin_outcome_unknown` with `ErrorKind` `outcome_unknown`; check the account before posting again. The post id comes only in the `x-restli-id` response header, so a lost answer leaves no `ReconciliationId` and the result says so. A failure to open the connection is a `transport_error`, now retryable because nothing was sent.
- HTTP errors map to the uniform codes (see [Publish failures](index.md#publish-failures-retry-after-and-reconciliation)): `429` is `rate_limited` and retryable, `401` `unauthorized`, `403` `forbidden`, any other 4xx `invalid_request`, and a 5xx `server_error`, which is not retryable because no idempotency is documented and the post may exist. The description keeps the status (`HTTP 429: ...`), `HttpStatus` holds it and `RetryAfter` is read from `Retry-After` when LinkedIn sends one (not confirmed live).
- A returned post id must be `urn:li:share:{digits}` or `urn:li:ugcPost:{digits}`, otherwise the publish fails with the non-retryable `invalid_publish_response`. The status adapter refuses any other id (`invalid_post_id`) and reports a timeout as `request_timeout`.
- Idempotency: a nonblank caller key is required (`missing_idempotency_key`, not retryable, no request sent); no key is derived from the caption, so supply a key that is unique per intended post and identical on every retry. The key is sent as `X-Lari-Idempotency-Key`, a client-defined header; LinkedIn documents no idempotency key for this call, so the key is local and provider-side deduplication is not established.
- The access token is not refreshed by the package; the host owns OAuth and token rotation. Failure text has the token redacted before truncation.

## Limitations

`Lari.AI.Social.LinkedIn.Tests` use fake HTTP handlers. They check adapter key forwarding but do not assert the HTTP idempotency header. The adapter sends the documented dotted member names `com.linkedin.ugc.ShareContent` and `com.linkedin.ugc.MemberNetworkVisibility`. The offline tests do not cover what depends on your LinkedIn app: product approval and scopes for the author, the accepted `LinkedIn-Version` header value, rate limits and post length enforcement.

### Live tests

The opt-in suite `LinkedInLiveContractTests` calls the real API with your own token and a dedicated test member or organization; see the [runbook](../operations/live-provider-tests.md#linkedin-suite). It is skipped unless `LARI_TEST_LIVE_LINKEDIN=1` and a token are set, publishing steps also need `LARI_TEST_LIVE_LINKEDIN_ALLOW_PUBLIC_POST=1`, and `LARI_TEST_LIVE_LINKEDIN_MAX_ACTIONS` (default 10) caps the provider actions of a run.

| Live test | What it checks | Notes |
| --- | --- | --- |
| `post-read-delete` | Publish one post, read its status, delete it | Public post for a few seconds; the delete route is test-only (the adapter has no delete) |
| `same-key-twice` | Two publishes with the same idempotency key: same post, duplicate or rejection | Records the observed behavior; the key is local, not a provider guarantee |
| `different-keys-same-text` | Two publishes of the same text with different keys | Records how LinkedIn answers the second |
| `bad-token` | Invalid token maps to the uniform error code | Read-only |

## Related documentation

[Social packages](index.md), [publishing idempotency and status](index.md#media-publishing), [package inventory](../packages/index.md).
