← [Social](index.md) · [Documentation home](../README.md)

# YouTube

> Social adapter: publishes to a public social network account. It is not a messaging channel; see [Channels versus Social](channels-versus-social.md).

`Lari.AI.Social.YouTube` uploads one video through the YouTube Data API v3, reads its processing status and can delete a video the connected channel owns. Module id: `youtube`. It has no inbound events, comments or playlist handling. The host owns Google OAuth, token refresh, the channel and tenant policy. The parent page is [Social packages](index.md).

## Capabilities

- `YouTubeContentPublishingAdapter` (`IContentPublishingAdapter`, network `youtube`) uploads exactly one `video/*` asset read from the tenant's `social-media` storage. The description is the caption (at most 5,000 characters); the title is `youtube.title` or the caption's first line cut to 100 characters.
- `YouTubePublishingStatusAdapter` reads `GET /youtube/v3/videos?part=status`: `processed` and `uploaded` are `Published` (with a `https://www.youtube.com/watch?v={videoId}` permalink), `deleted` is `NotFound`, `failed` and `rejected` are `Failed`, anything else is `Processing`.
- `IYouTubeVideoDeleteClient` (`YouTubeDataApiVideoDeleteClient`) deletes a video; see below.
- Not supported: resumable upload across attempts, token refresh, thumbnails, playlists, Shorts versus long-form validation (the contract carries no dimensions or duration), and metadata updates after upload.

## Execution flow

```mermaid
sequenceDiagram
    participant H as Host
    participant A as YouTubeContentPublishingAdapter
    participant S as Tenant social-media storage
    participant C as YouTubeDataApiUploadClient
    participant Y as YouTube
    H->>A: PublishAsync(PublishableContent)
    A->>S: GetInfoAsync (content type, size)
    A->>C: PublishAsync
    C->>Y: POST /upload/youtube/v3/videos?uploadType=resumable
    Y-->>C: session Location (https, googleapis.com)
    C->>S: OpenReadAsync (stream)
    C->>Y: single PUT of the video
    Y-->>C: video id
    C-->>H: PublishResult
```

The adapter requires the tenant and a nonblank idempotency key; the key is sent as `Idempotency-Key` on the session request. The YouTube Data API documents no idempotency key for `videos.insert`, so the key is local and deduplication by YouTube is not established.

## Registration

```csharp
services.AddYouTube(configuration);
```

Package `Lari.AI.Social.YouTube`. It references Storage: register a storage implementation and a `social-media` usage for each tenant that publishes. `AddYouTube` registers the upload client, the delete client and the status adapter.

## Configuration

Module `youtube` (`Modules:youtube:*`, fallback `YOUTUBE_*`).

| Key | Required / default | Secret | Effect |
| --- | --- | --- | --- |
| `ApiBaseUrl` | `https://www.googleapis.com` | no | Base address; must be an absolute `https` URL without user info for deletion. |
| `AccessToken` | required unless an account credential supplies one | yes | OAuth token. Publishing needs the `youtube.upload` scope; deletion needs `youtube.force-ssl` (or `youtube`). |
| `PrivacyStatus` | `private` | no | Default privacy; `youtube.privacy_status` overrides it per post. |
| `RequestTimeoutSeconds` | 15 | no | Time limit of one call that is not the upload, 1 to 3600. Environment fallback `YOUTUBE_REQUEST_TIMEOUT_SECONDS`. |
| `UploadTimeoutSeconds` | 300 | no | Time limit of the upload `PUT`, 1 to 3600. Environment fallback `YOUTUBE_UPLOAD_TIMEOUT_SECONDS`. A malformed or out-of-range value fails options validation. |

Per-post fields (`youtube.privacy_status`, `youtube.contains_synthetic_media`, `youtube.made_for_kids`, `youtube.paid_placement`, `youtube.title`, `youtube.category_id`, `youtube.tags`, `youtube.publish_at`) are listed in the [platform metadata table](platform-metadata.md#keys).

## Security, limits and failures

**YouTube.** The video is streamed with one `PUT` whose `Content-Length` is the stored size (`X-Upload-Content-Length` declares it at session start). A single `PUT` is not resumable after a network error, and the OAuth token is not refreshed. The upload requires `youtube.made_for_kids` (`missing_made_for_kids`); `youtube.publish_at` requires the `private` privacy status (`invalid_publish_at`) and is sent as UTC ISO 8601. The session is opened under `YouTubeOptions.RequestTimeoutSeconds` (default 15) and the `PUT` under `YouTubeOptions.UploadTimeoutSeconds` (default 300), each with a linked deadline; responses are read within 256 KiB and the client uses a handler that never follows redirects. The `Location` of the session must be `https`, without user info, on `googleapis.com` (or a subdomain) or on the configured API host, otherwise nothing is uploaded (`invalid_init_response`). A timeout or an ambiguous transport failure of the `PUT` is the non-retryable `youtube_outcome_unknown` with `ErrorKind` `outcome_unknown` (the video may exist; check the channel before uploading again). The video id is returned only by the final response and the session address is not an identifier the status adapter can read, so the result carries no `ReconciliationId` and says so; list the channel's uploads. A timeout when opening the session is the retryable `request_timeout` (`transport_error`) because no video was sent. Statuses map to the uniform codes (see [Publish failures](index.md#publish-failures-retry-after-and-reconciliation)): at the session start `429` is `rate_limited`, `401` `unauthorized`, `403` `forbidden`, another 4xx `invalid_request`, and a 5xx `server_error` that is retryable because no video exists yet; at the `PUT` the code stays `upload_failed` with the same `ErrorKind`, a `429` is retryable and a 5xx is not (the video may be stored). `HttpStatus` holds the status, the description starts with `HTTP {status}` and `RetryAfter` is read from `Retry-After` when Google sends one. A video id must be eleven URL-safe characters before it is placed in a status request (`invalid_video_id`), and a returned id that is not one fails with `invalid_upload_response`. The client keeps no upload session between attempts: every attempt opens its own session, so a failed attempt is never resumed and a session URI is never reused. Failure text has the token and the session secret redacted before truncation, including transport errors.

**YouTube video deletion.** `IYouTubeVideoDeleteClient` (`YouTubeDataApiVideoDeleteClient`, registered by `AddYouTube`) removes a video the connected channel owns with `DELETE /youtube/v3/videos?id={videoId}` (`videos.delete`). Quota cost: 50 units per call against the project's daily Data API quota (the default grant is 10,000 units for the general endpoints; an upload is counted separately, at 1 unit in the `videos.insert` bucket of 100 calls per day). OAuth scope: the token needs `https://www.googleapis.com/auth/youtube.force-ssl` (or the broader `youtube`, or `youtubepartner`); the `youtube.upload` scope used for publishing does not allow a delete, so a host that publishes and deletes must authorize both scopes. The quota cost and the scopes come from the YouTube Data API reference for `videos.delete` and the "Determine quota cost" page; tests against the real service do not cover this call. `DeleteVideoAsync(YouTubeVideoDeleteRequest, CancellationToken)` returns `YouTubeVideoDeleteResult` with a `Status` of `Deleted` (HTTP 204), `AlreadyGone` (404 with reason `videoNotFound`) or `Failed`; `IsGone` is true for the first two. Because `DELETE` is idempotent, a repeated call after a success reports `AlreadyGone`, so a timeout (`request_timeout`) or a transport failure (`transport_error`) is retryable here, unlike the upload where the outcome is unknown and not retryable. A 404 without the `videoNotFound` reason (for example a wrong API host) is a failure with code `404`, never a silent success. Error mapping: `youtube_quota_exceeded` (`quotaExceeded`, `dailyLimitExceeded`; not retryable until the quota resets), `youtube_rate_limited` (`rateLimitExceeded`, `userRateLimitExceeded`; retryable), `youtube_insufficient_scope` (`insufficientPermissions` or `ACCESS_TOKEN_SCOPE_INSUFFICIENT`; reauthorize with the right scope), `youtube_forbidden` (any other 403, for example a video of another channel), `youtube_unauthorized` (401, expired or revoked token), otherwise the HTTP status as the code (429 and 5xx retryable). Before any request the client rejects an id that is not eleven URL-safe characters (`invalid_video_id`), a missing token (`provider_not_configured`), a selected account without an active credential (`channel_account_not_authorized`) and an API base address that is not an absolute `https` URL without user info (`invalid_configuration`, so the token is never sent in clear text). The call runs under `YouTubeOptions.RequestTimeoutSeconds`, reads at most 256 KiB, never follows redirects and redacts the token from failure text. A host that needs its own abstraction (for example `IYouTubeVideoDeleter`) implements it over `IYouTubeVideoDeleteClient`; `YouTubeVideoDeleteRequest` carries the video id plus an optional tenant id and platform metadata (`channelAccountId`) to select a per-account credential.

## Limitations

`Lari.AI.Social.YouTube.Tests` cover the adapter, upload client, status adapter and hardening paths against fake handlers (the `Idempotency-Key` header is asserted). The offline tests do not cover what depends on your Google project and channel: the upload session protocol against a real channel, quota and scope behavior (including the delete quota and scope above), `made_for_kids` enforcement and the status values the API returns.

### Live tests

The opt-in suite `YouTubeLiveContractTests` calls the real Data API with your own OAuth token; see the [runbook](../operations/live-provider-tests.md#youtube-suite). It is skipped unless `LARI_TEST_LIVE_YOUTUBE=1` and a token are set, and `LARI_TEST_LIVE_YOUTUBE_MAX_ACTIONS` (default 4) caps the provider actions of a run. Uploads are `private` and the suite deletes the video again. Compare the quota the Google Cloud console reports with the suite's own estimate.

| Live test | What it checks | Notes |
| --- | --- | --- |
| `private-upload-status-delete` | Upload a small private video, read its status, delete it | Needs the upload and a delete scope; costs Data API quota |
| `bad-token` | Invalid token maps to the uniform error code | Read-only |

## Related documentation

[Social packages](index.md), [media publishing and idempotency](index.md#media-publishing), [package inventory](../packages/index.md).
