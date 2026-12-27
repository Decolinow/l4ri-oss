← [Providers](index.md) · [Documentation home](../README.md)

# HeyGen (`Lari.AI.Providers.HeyGen`)

The package adds talking-avatar video for the module `heygen-media`: an image plus speech in, a lip-synced video out. It references `Lari.AI.Core` only and talks to the HeyGen REST API with a plain `HttpClient`; there is no vendor SDK. The factory is an `ITalkingAvatarGenerationClientFactory`; the client implements `ITalkingAvatarGenerationClient` and `IAsyncGenerationClient<TalkingAvatarGenerationRequest, TalkingAvatarGenerationResult>`.

## Authentication

Every call to the API sends the key in the `x-api-key` header. The key is never put in a URL, a log line or an exception message (a response body that echoes it is redacted). Result downloads carry no credentials.

## Module parameters

Tenant values override host values the way every module does. Only `ApiKey` is secret, and it needs an encryption service to be stored per tenant.

| Parameter | Required | Secret | Default | Meaning |
| --- | --- | --- | --- | --- |
| `ApiKey` | yes | yes | none | HeyGen API key. |
| `BaseUrl` | no | no | `https://api.heygen.com` | API base URL. |
| `Mode` | no | no | `image` | `type` of the create-video request when no stored avatar is used. |
| `Resolution` | no | no | `720p` | `720p` or `1080p`. A plan may cap it; the answer's `resolution_note` is returned in the status `Note`. |
| `AspectRatio` | no | no | `9:16` | `16:9` or `9:16`. |
| `Fit` | no | no | `cover` | `cover` or `contain`. |
| `Engine` | no | no | empty | Engine name; not sent when empty. |
| `Expressiveness` | no | no | empty | Expressiveness; not sent when empty. |
| `DefaultVoiceId` | no | no | empty | Voice used for a script when the request names none. |
| `PollIntervalSeconds` | no | no | `5` | Seconds between status checks in `GenerateAsync`. |
| `MaxPollAttempts` | no | no | `240` | Status checks before `GenerateAsync` gives up. |
| `TimeoutSeconds` | no | no | `1800` | Timeout of one HTTP call. |
| `MaxRetryAfterSeconds` | no | no | `60` | Longest `Retry-After` waited out before a retry; a longer one ends the call with the rate-limit failure. |
| `MaxDurationSeconds` | no | no | `180` | Longest requested duration. |
| `PreferAssetUpload` | no | no | `true` | Upload image and audio bytes as assets. When `false`, a request with bytes is refused. |
| `EnablePersistentAvatars` | no | no | `false` | Allow `AvatarId` in a request. |
| `DownloadHostAllowlist` | no | no | `heygen.ai` | Comma-separated hosts a result may be downloaded from (the host itself and its subdomains, so `files.heygen.ai` is covered). The list is host policy (`Lari:Providers:HeyGen:DownloadHostAllowlist`, comma-separated or indexed); this tenant value can only narrow it, never add a host. |
| `MaxDownloadBytes` | no | no | `500000000` | Largest video downloaded. |

## Speech sources

Exactly one image source (bytes with a content type, or an `https` URL) and exactly one speech source: an audio file (bytes or an `https` URL), or a script with a voice. The checks of `TalkingAvatarGenerationRequestValidator` run first, then these: a script has at most 5000 characters, the aspect ratio, resolution and fit are in the lists above, the duration is at most `MaxDurationSeconds`, and `AvatarId` needs `EnablePersistentAvatars`. A request that fails any check throws `ArgumentException` before any request is sent.

```json
{ "type": "image", "image": { "type": "url", "url": "(signed https URL)" }, "audio_url": "(signed https URL)", "aspect_ratio": "9:16", "resolution": "720p", "fit": "cover" }
```

With a script the body carries `script` and `voice_id` instead of `audio_url`. Image and audio URLs are signed: the package never logs them, and neither should the caller.

## Idempotency and replay

`SubmitAsync(request, idempotencyKey)` sends the key as the `Idempotency-Key` header of `POST /v3/videos`; without a key no header is sent. According to the API reference, a key has 1 to 255 characters from letters, digits, `_`, `:`, `.` and `-`; the same key within 24 hours replays the original answer; and a request that arrives while the original is still running gets a 409 with the code `request_in_progress`. This behaviour was read from the reference and was not checked against the live service.

The client never makes a key up. Use your own attempt id, so that a replay after a restart reuses it; without a key a retry can create and bill a second video.

## Status values

| HeyGen status | `GenerationJobState` |
| --- | --- |
| `waiting`, `pending`, `processing`, and any value the client does not know | `InProgress` |
| `completed` | `Completed` |
| `failed` | `Failed`, with `FailureCode` and a bounded `FailureMessage`; nothing is downloaded |

`GetResultAsync` throws `InvalidOperationException` when the video is not completed. The handle holds the video id and, when HeyGen sent one, the resolution note; persist it and pass it to any client instance to check or fetch the video after a restart. `GenerationJobHandle.ModelId` and the result `ModelId` are the engine when one was sent, otherwise null.

## Deleting a video

The client implements `IDeletableGenerationClient`: `DeleteAsync` reads the video and then calls `DELETE /v3/videos/{id}`, which removes it and its files for good. HeyGen documents no way to cancel a video, so one still being made is reported as `JobActive` and left alone; there is no `ICancelableGenerationClient`.

## Errors

The error body is read as `error.code` and `error.message`, bounded at 500 characters.

| Answer | Category | Retried |
| --- | --- | --- |
| 400, 422 | `InvalidRequest` (the provider code is in `ErrorCode`) | no |
| 401, 403 | `Unauthorized` | no |
| 404 | `NotFound` | no |
| 409 `resource_not_ready`, `request_in_progress`, `voice_not_ready` | `NotReady` | yes, up to 3 times, with the same key |
| other 409 (for example `conflict`: a key reused with another body) | `Conflict` | no |
| 429 | `RateLimited` | yes, after `Retry-After`, up to 3 times |
| 429 `quota_exceeded` | `QuotaExceeded` | no |
| 5xx | `Unavailable` | yes, with exponential delay, up to 3 times |
| timeout after the request was sent | `IsOutcomeUnknown = true` | once, and only for a read or a create that has an idempotency key |

All of them surface as `HeyGenException` (an `HttpRequestException`). When `GenerateAsync` stops polling it throws one with an inner `TimeoutException`, `IsOutcomeUnknown = true` and the `Handle` of the video, which is still running at HeyGen.

## Asset upload and limits

Bytes are uploaded with `POST /v3/assets` (multipart, part `file`) and referenced by asset id: `image: { "type": "asset_id", ... }` and `audio_asset_id`. A URL source is never uploaded. A file over 50 MB, or an image over 32 MB, is refused locally before any request. The upload is not repeated after a timeout.

## Download rules

The result URLs come from a response body, so they are checked before they are fetched. Only `https` URLs on a host of `DownloadHostAllowlist` are downloaded: the host must equal an entry or end with `.` plus the entry. IP-literal hosts are refused. At most one redirect is followed, by hand, with the same checks. A declared length over the cap fails before the body is read and an undeclared length is counted while reading, with an `InvalidDataException` that mentions the maximum download size. The video must start like an MP4 and is capped by `MaxDownloadBytes`; the thumbnail (PNG, JPEG or WebP) and the subtitle are capped at 10 MB. The subtitle must be strict UTF-8 SRT text (an index line followed by a time line, no control characters); a file that is not is refused. The returned content types come from what was validated (`video/mp4`, `image/png`, `image/jpeg` or `image/webp`, `application/x-subrip`), never from the response header. The named `HttpClient` resolves every connection itself and refuses a private, loopback, link-local, carrier-grade NAT or metadata destination; set `Lari:Providers:HeyGen:AllowPrivateDestinations` to `true` only behind a private egress proxy that enforces the destination policy itself.

## Why `Engine`, `Expressiveness` and the motion prompt are not sent by default

The accepted values depend on the account and the type of request, and an unsupported value makes the request fail. They are sent only when a request or the module sets them: `Engine` and `Expressiveness` from the request or the module, and the request `Prompt` as `motion_prompt`.

## Registration and tenant configuration

```csharp
services.AddHeyGen();
```

The call registers the descriptor `heygen-media`, the options and the `ITalkingAvatarGenerationClientFactory`. The host key is read from `Modules:heygen-media:ApiKey`, then `Lari:Providers:HeyGen:ApiKey`, then `HEYGEN_API_KEY`. The named `HttpClient` has no timeout of its own and does not follow redirects. Enable the module per tenant and set its parameters through the module administration API.

## Tests

The package tests run on recorded fixtures with the shared `FakeHttpMessageHandler`; they need no network and no credential. The media fixtures are synthetic placeholders. An opt-in live contract test (`HeyGenLiveContractTests`) uploads a one-pixel PNG as an asset and expects an asset id; it spends no render credits and is skipped unless `LARI_TEST_LIVE_HEYGEN=1` and `LARI_TEST_LIVE_HEYGEN_API_KEY` are set (see [Live contract tests](index.md#live-contract-tests)). Video creation, status polling, download and the idempotency behavior described above are covered by the offline tests only. Stored avatars (`POST /v3/avatars`) and webhooks are out of scope.
