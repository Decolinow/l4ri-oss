← [Social](index.md) · [Documentation home](../README.md)

# TikTok

> Social adapter: publishes to a public social network account. It is not a messaging channel; see [Channels versus Social](channels-versus-social.md).

`Lari.AI.Social.TikTok` publishes one video per post through the TikTok Content Posting API and reads the publish status. Module id: `tiktok`. It is a publishing adapter only: no inbound events, photo posts, comments or deletion. The host owns the OAuth flow, token refresh, the creator account and tenant policy. The parent page is [Social packages](index.md).

## Capabilities

- `TikTokContentPublishingAdapter` (`IContentPublishingAdapter`, network `tiktok`) uploads exactly one video (`video/*`) with a caption of at most 2,200 characters (`TikTokAssetSpec`). The video is read from the tenant's `social-media` storage.
- Two modes, chosen by `tiktok.mode` or `DefaultMode`: `inbox` (default, the video becomes a draft the creator finishes in the TikTok app) and `direct` (posted with a privacy level).
- `TikTokPublishingStatusAdapter` calls `POST /v2/post/publish/status/fetch/` and maps `publish_complete` to `Published`, `failed` and `publish_failed` to `Failed`, `expired` to `NotFound`, `processing_upload`, `processing_download`, `send_to_user_inbox` and `in_progress` to `Processing`, anything else to `Unknown`. It returns no permalink.
- The publish call does not poll for the final published state: success means TikTok accepted the video for asynchronous processing.
- Not supported: photo posts, several videos, aspect-ratio or duration validation before upload (the contract carries no dimensions; only the creator's maximum duration is checked when `tiktok.video_duration_sec` is given), native scheduling and deletion.

## Execution flow

```mermaid
sequenceDiagram
    participant H as Host
    participant A as TikTokContentPublishingAdapter
    participant S as Tenant social-media storage
    participant C as TikTokApiClient
    participant T as TikTok
    H->>A: PublishAsync(PublishableContent)
    A->>S: GetInfoAsync (content type, size)
    A->>C: PublishAsync
    C->>T: creator_info/query (direct mode)
    C->>T: video/init (or inbox/video/init)
    T-->>C: publish_id + signed upload URL
    C->>S: OpenReadAsync (stream)
    C->>T: sequential chunked PUT to the upload URL
    C-->>H: PublishResult (publish_id)
    H->>T: later: status/fetch via the status adapter
```

The adapter requires the tenant and an idempotency key, resolves the storage for the tenant, and streams the object; it never loads the whole file.

## Registration

```csharp
services.AddTikTok(configuration);
```

Package `Lari.AI.Social.TikTok`. It references Storage: register a storage implementation and a `social-media` usage for each tenant that publishes (see [Storage integration](../storage/channel-integration.md)). The module declares `ApiBaseUrl`, `AccessToken`, `OpenId` and `DefaultMode`.

## Configuration

Module `tiktok` (`Modules:tiktok:*`, fallback `TIKTOK_*`, for example `TIKTOK_DEFAULT_MODE`).

| Key | Required / default | Secret | Effect |
| --- | --- | --- | --- |
| `ApiBaseUrl` | `https://open.tiktokapis.com` | no | Base address. |
| `AccessToken` | required unless an account credential supplies one | yes | OAuth token with the video publish scope. |
| `OpenId` | optional | no | Informational: the access token identifies the creator, so this value is not sent. |
| `DefaultMode` | `inbox` | no | Mode used when the content sets no `tiktok.mode`. |
| `ChunkSizeBytes` | 10 MiB | no | Upload chunk size in bytes; TikTok accepts 5 to 64 MiB per chunk and any other value fails options validation. Environment fallback `TIKTOK_CHUNK_SIZE_BYTES`. |
| `RequestTimeoutSeconds` | 15 | no | Time limit of one call that is not a chunk upload (init, creator info, status), 1 to 3600. Environment fallback `TIKTOK_REQUEST_TIMEOUT_SECONDS`. |
| `UploadTimeoutSeconds` | 300 | no | Time limit of one chunk `PUT`, 1 to 3600. Environment fallback `TIKTOK_UPLOAD_TIMEOUT_SECONDS`. |
| `IdempotencyKeyHonoured` | `false` | no | Environment fallback `TIKTOK_IDEMPOTENCY_KEY_HONOURED`; set to `true` only after TikTok confirms the init endpoint honours `Idempotency-Key`. |

Per-post fields (`tiktok.mode`, `tiktok.privacy_level`, `tiktok.video_duration_sec`, `tiktok.disable_comment`, `tiktok.disable_duet`, `tiktok.disable_stitch`, `tiktok.brand_content`, `tiktok.brand_organic`, `tiktok.is_aigc`, `tiktok.cover_ms`) are listed in the [platform metadata table](platform-metadata.md#keys).

## Security, limits and failures

**TikTok.** The adapter reads the content type and size with `IObjectStorage.GetInfoAsync` and streams the video with `OpenReadAsync`; it never loads the whole file. The client declares `source_info` with `chunk_size` and `total_chunk_count` and sends one sequential `PUT` per chunk with its `Content-Range`. `TikTokOptions.ChunkSizeBytes` (default 10 MB; TikTok accepts 5 MB to 64 MB, a video not larger than one chunk is sent whole, and the last chunk absorbs the remainder) sets the chunk size. The upload URL is signed: no `Authorization` header is sent to it and it is not logged. Before a direct post the client asks TikTok for the creator's allowed privacy levels and maximum duration (`ITikTokClient.QueryCreatorInfoAsync`, which shares the publish rate limit) and fails with `privacy_level_not_allowed` or `video_too_long` before the init request. A direct post fails closed: when the creator information cannot be read (a failed, rate-limited or malformed answer, or no privacy levels in it) the publish fails with the non-retryable `creator_info_unavailable` and nothing is sent. An inbox post keeps the best-effort check: the information is read only when `tiktok.video_duration_sec` is given, and an unreadable answer lets the post continue. `tiktok.mode = inbox` uploads to the creator's inbox as a draft (`/v2/post/publish/inbox/video/init/`, `source_info` only, no privacy level); `inbox` is the default (configurable, see below) and `direct` requires `tiktok.privacy_level`.

**TikTok default mode and errors.** A publish that sets no `tiktok.mode` now uses `TikTokOptions.DefaultMode` (`Modules:tiktok:DefaultMode` or `TIKTOK_DEFAULT_MODE`), which defaults to `inbox`: the video is uploaded as a draft and the creator finishes the post in the TikTok app. A caller that sends no mode creates a draft. Set `DefaultMode` to `direct`, or send `tiktok.mode = direct` with `tiktok.privacy_level`, to post directly. Content that sets `tiktok.mode` is not affected. Failures carry a stable `ErrorCode` and a `Retryable` flag. Retryable: `rate_limit_exceeded`, `internal`, `internal_error`, a `transport_error` that happened before the init request left (name resolution, a refused connection, the TLS handshake), and HTTP status 408, 429 and 5xx. A `transport_error` after the init request may have been sent (a reset, a dropped connection) is not retryable, because a retry could open a second publish and no TikTok reference documents that the init endpoint honours `Idempotency-Key`; set `TikTokOptions.IdempotencyKeyHonoured` to `true` only after TikTok has confirmed it. A provider error code that is not 1 to 64 characters of `a-z`, `0-9` and `_` is reported as `unknown_error` (not retryable) with the sanitized message instead of being copied into `ErrorCode`. Not retryable: `creator_info_unavailable`, `access_token_invalid`, `scope_not_authorized`, `scope_permission_missed`, `unaudited_client_can_only_post_to_private_accounts`, `url_ownership_unverified`, `spam_risk*`, `reached_active_user_cap` and `invalid_param`. The optional `tiktok.video_duration_sec` metadata key (whole seconds, `PlatformMetadataKeys.TikTok.VideoDurationSeconds`) is checked against the creator's maximum duration before any upload starts; a longer video fails with `video_too_long`.

- Every call goes through `OutboundHttp`: a linked deadline per call (`RequestTimeoutSeconds`, default 15 s; the chunk `PUT` runs under `UploadTimeoutSeconds`, default 300 s), a response read bounded to 256 KiB (`response_too_large`, not retryable) and a handler that never follows redirects (a 3xx answer is a non-retryable failure: for the init call and a chunk the status is in `HttpStatus` and the kind is `invalid_request`, for the status fetch the code is the HTTP status). Failure text is redacted of the access token (`Bearer`, `access_token=`) and cut to 1,000 characters. A timeout of the init call is `tiktok_outcome_unknown` with `ErrorKind` `outcome_unknown` (not retryable unless `IdempotencyKeyHonoured` is true, because a publish may have been opened; the answer carries the publish id, so a lost answer leaves no `ReconciliationId`); a timeout of a chunk is `request_timeout` (`transport_error`) and may be retried. **Reconciliation:** once the init has succeeded, every failure of the video upload (a chunk status, timeout or transport error, with the code `upload_failed`, `request_timeout` or `transport_error`) carries the publish id in `ReconciliationId`; pass it to `TikTokPublishingStatusAdapter` to see how far the publish got. The retry flags are unchanged (a retry opens a new publish).
- Uniform kinds: a documented TikTok code keeps its code and gets a kind (`access_token_invalid` `unauthorized`; `scope_not_authorized`, `scope_permission_missed`, `unaudited_client_can_only_post_to_private_accounts`, `url_ownership_unverified`, `reached_active_user_cap` and `spam_risk*` `forbidden`; `rate_limit_exceeded` `rate_limited`; `internal` and `internal_error` `server_error`; `invalid_param` and the file checks `invalid_request`); a status without an error envelope is the uniform code of its status (`429` `rate_limited`, `401` `unauthorized`, `403` `forbidden`, another 4xx `invalid_request`, 408 and 5xx `server_error`, retryable as before) with the description `HTTP {status}: ...`. `HttpStatus` holds the status and `RetryAfter` is read from `Retry-After` when TikTok sends one. See [Publish failures](index.md#publish-failures-retry-after-and-reconciliation). The `upload_url` returned by init must be an absolute `https` URL without user info, otherwise the publish fails with `invalid_upload_url` before any `PUT`. The upload URL never receives the `Authorization` header.
- Idempotency: a nonblank key is required (`missing_idempotency_key`) and is sent as `Idempotency-Key`; TikTok documents no idempotency for the init endpoint, so the key is local and provider-side deduplication is not established (`IdempotencyKeyHonoured` stays false). Content without a tenant fails with `tenant_required` and a missing object with `asset_not_found`.

## Limitations

`Lari.AI.Social.TikTok.Tests` cover the adapter and the API client against fake handlers (chunking, `Content-Range`, creator info, mode defaults, error mapping and the `Idempotency-Key` header). The offline tests do not cover what depends on your TikTok app: its audit state and scopes, the private-account restriction of unaudited clients, the status payloads, chunk limits and whether the init endpoint honors the idempotency header.

### Live tests

The opt-in suite `TikTokLiveContractTests` calls the real API with your own token; see the [runbook](../operations/live-provider-tests.md#tiktok-suite). It is skipped unless `LARI_TEST_LIVE_TIKTOK=1` and a token are set, a direct post needs `LARI_TEST_LIVE_TIKTOK_ALLOW_DIRECT=1`, and `LARI_TEST_LIVE_TIKTOK_MAX_ACTIONS` (default 10) caps the provider actions of a run. TikTok drafts cannot be removed by API: delete them in the TikTok app.

| Live test | What it checks | Notes |
| --- | --- | --- |
| `creator-info` | Privacy levels, maximum duration and interaction flags offered to the creator | Read-only; shares the publish rate limit |
| `inbox-upload` | Upload a file as an inbox draft and read the status | Leaves one draft |
| `same-key-twice` | Whether the init endpoint honors, ignores or rejects `Idempotency-Key` | Leaves two drafts; `IdempotencyKeyHonoured` stays false |
| `direct-private` | Direct post with the most restrictive privacy level offered | Private test account only |
| `bad-token` | Invalid token maps to the uniform error code | Read-only |

## Related documentation

[Social packages](index.md), [media publishing and idempotency](index.md#media-publishing), [package inventory](../packages/index.md).
