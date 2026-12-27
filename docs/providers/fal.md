← [Providers](index.md) · [Documentation home](../README.md)

# fal (`Lari.AI.Providers.Fal`)

The package adds image-to-video for the module `fal-media`, through the fal queue API. It references `Lari.AI.Core` only and talks to fal with a plain `HttpClient`; there is no vendor SDK. The default model is Kling 2.6 Pro image-to-video (`fal-ai/kling-video/v2.6/pro/image-to-video`).

The factory is an `IVideoGenerationClientFactory`, the same port Runway uses. The client it returns supports image-to-video only: `GenerateAsync` (text to video) throws `NotSupportedException`. Reach the capability with `client as IImageToVideoGenerationClient`, or the restart-safe calls with `client as IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult>`.

## Authentication

Every call to the queue sends `Authorization: Key <ApiKey>`. The key is never put in a URL, a log line or an exception message (a response body that echoes it is redacted). The result download carries no `Authorization` header.

## Module parameters

Tenant values override host values the way every module does. Only `ApiKey` is secret, and it needs an encryption service to be stored per tenant.

| Parameter | Required | Secret | Default | Meaning |
| --- | --- | --- | --- | --- |
| `ApiKey` | yes | yes | none | fal API key. |
| `BaseUrl` | no | no | `https://queue.fal.run` | Queue base URL. https only, on a host of the operator list `Lari:Providers:Fal:AllowedBaseHosts` (default `fal.run`, which covers `queue.fal.run`); the API key is sent there, so any other host is rejected. URLs the queue returns must be on this host. |
| `ModelId` | no | no | `fal-ai/kling-video/v2.6/pro/image-to-video` | Model path appended to the base URL. |
| `NegativePrompt` | no | no | `face drift, distorted hands, extra fingers, changed hairstyle` | Terms the video should avoid. |
| `GenerateAudio` | no | no | `false` | Native audio of the video. Off by default; it can change the price. |
| `EnableSafetyChecker` | no | no | `true` | Provider safety checker. |
| `PollIntervalSeconds` | no | no | `3` | Seconds between status checks in `GenerateFromImageAsync`. |
| `MaxPollAttempts` | no | no | `200` | Status checks before the call gives up. |
| `StartTimeoutSeconds` | no | no | `600` | Sent as `X-Fal-Request-Timeout`: how long a request may wait in the queue before it starts. |
| `TimeoutSeconds` | no | no | `900` | Timeout of one HTTP call. |
| `MaxRetryAfterSeconds` | no | no | `60` | Longest `Retry-After` waited out before a retry; a longer one ends the call with the rate-limit failure. |
| `MaxDurationSeconds` | no | no | `10` | Longest video; the model accepts 5 or 10 seconds. |
| `DownloadHostAllowlist` | no | no | `fal.media` | Comma-separated hosts a result may be downloaded from (the host itself and its subdomains). The list is host policy (`Lari:Providers:Fal:DownloadHostAllowlist`, comma-separated or indexed); this tenant value can only narrow it, never add a host. |
| `MaxDownloadBytes` | no | no | `200000000` | Largest result downloaded. |

## The start image

The caller must pass a short-lived signed `https` URL of the start image in `VideoImageGenerationRequest.ImageUri`. The package never turns image bytes into a data URI: a missing, relative or `http` URL is refused with `ArgumentException` before any request. The URL is signed, so it is never logged by the package; do not log it either.

The prompt must not be blank and has at most 2500 characters. The duration must be 5 or 10 seconds and at most `MaxDurationSeconds`. The duration is sent as a string, as the model expects.

## Status transitions

`GetStatusAsync` calls the status URL fal returned on submit (it is never rebuilt from the model id).

| fal status | `GenerationJobState` |
| --- | --- |
| `IN_QUEUE`, `IN_PROGRESS` | `InProgress` |
| `COMPLETED` | `Completed` |
| `COMPLETED` with an `error` | `Failed`, with `FailureCode` from `error_type` and a bounded `FailureMessage`; nothing is downloaded |

`GetResultAsync` checks the status once, throws `InvalidOperationException` when the render is not completed, then fetches the response URL and downloads the video. The video is returned as bytes in `VideoGenerationResult.Video.Content`.

## Recovering a render with a stored handle

`SubmitAsync` returns a `GenerationJobHandle`. Its `ProviderData` holds `statusUrl`, `responseUrl`, `cancelUrl` and `durationSeconds`. Persist the whole handle and pass it back unchanged to any client instance, also after a restart, to check or fetch the render without paying for a second one. The handle holds signed URLs of the queue: do not log it. A handle URL that is not `https` or not on the host of `BaseUrl` is refused before any request that carries the key.

When `GenerateFromImageAsync` stops polling after `MaxPollAttempts`, the render is still running at fal. It throws `FalException` with an inner `TimeoutException`, `IsOutcomeUnknown = true` and the `Handle` of the render, so the caller can keep waiting instead of submitting again.

## Cancel

`FalKlingImageToVideoClient.CancelAsync(handle)` sends `PUT` to the cancel URL. It belongs to this package and is not part of the Core contract.

| fal answer | `FalCancelOutcome` |
| --- | --- |
| 200 | `Cancelled` |
| 202 | `CancellationRequested` |
| 400 | `AlreadyCompleted` |
| 404 | `NotFound` |

Any other status is raised as a `FalException`.

## Errors

| Status | Category | Retried |
| --- | --- | --- |
| 400, 422 | `InvalidRequest` | no |
| 401, 403 | `Unauthorized` | no |
| 404 | `NotFound` | no |
| 429 | `RateLimited` | yes, after `Retry-After`, at most 3 times |
| 5xx | `Unavailable` | yes, with exponential delay, at most 3 times |
| timeout after the request was sent | `IsOutcomeUnknown = true` | never: the call may already have been billed |

All of them surface as `FalException` (an `HttpRequestException`) with `Category`, `RetryAfter`, `IsOutcomeUnknown` and, when a render was already submitted, `Handle`. The response body in a message is bounded at 500 characters. A cancellation by the caller is not wrapped.

## Download rules

The result URL comes from a response body, so it is checked before it is fetched. Only `https` URLs on a host of `DownloadHostAllowlist` are downloaded: the host must equal an entry or end with `.` plus the entry, so `evilfal.media` and `fal.media.evil.test` are refused. IP-literal hosts are refused. At most one redirect is followed, by hand, and the new URL passes the same checks. A declared length over `MaxDownloadBytes` fails before the body is read and an undeclared length is counted while reading, with an `InvalidDataException` that mentions the maximum download size. The file must start like an MP4 (`ftyp` at bytes 4 to 7). The returned content type is `video/mp4`, decided by the validated signature, never the `content_type` of the response body or the `Content-Type` header. The named `HttpClient` resolves every connection itself and refuses a private, loopback, link-local, carrier-grade NAT or metadata destination (also when an allowed name resolves to one, and for IPv6 forms that embed an IPv4 address); set `Lari:Providers:Fal:AllowPrivateDestinations` to `true` only behind a private egress proxy that enforces the destination policy itself.

## Registration and tenant configuration

```csharp
services.AddFal();
```

The call registers the descriptor `fal-media`, the options and the `IVideoGenerationClientFactory`. The host key is read from `Modules:fal-media:ApiKey`, then `Lari:Providers:Fal:ApiKey`, then `FAL_KEY`. The named `HttpClient` has no timeout of its own (the client applies `TimeoutSeconds` per call) and does not follow redirects. Enable the module per tenant and set its parameters through the module administration API.

## Tests

The package tests run on recorded fixtures with the shared `FakeHttpMessageHandler`; they need no network and no credential. The video fixture is a few bytes with an MP4 signature. An opt-in live contract test (`FalLiveContractTests`) submits one 5-second render and cancels it at once; it is skipped unless `LARI_TEST_LIVE_FAL=1`, `LARI_TEST_LIVE_FAL_API_KEY` and `LARI_TEST_LIVE_FAL_IMAGE_URL` are set, and its estimated cost (about 0.50 USD) exceeds the default cap, so it also needs `LARI_TEST_LIVE_FAL_MAX_COST_USD` raised on purpose (see [Live contract tests](index.md#live-contract-tests)).
