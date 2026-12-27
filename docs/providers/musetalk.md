← [Providers](index.md) · [Documentation home](../README.md)

# MuseTalk local talking-avatar provider (`Lari.AI.Providers.MuseTalk`)

`Lari.AI.Providers.MuseTalk` is the .NET adapter for the `musetalk-media`
module. It sends image or video reference bytes plus audio bytes to an
operator-configured MuseTalk-compatible HTTP service and returns a lip-synced
MP4. The NuGet package contains the client only: it does not include the
MuseTalk model, Python/FastAPI service, CUDA, or GPU queue.

The adapter is implemented in
[`MuseTalkTalkingAvatarClient`](../../Lari/Lari.AI.Providers.MuseTalk/Media/MuseTalkTalkingAvatarClient.cs),
registered by
[`AddMuseTalk`](../../Lari/Lari.AI.Providers.MuseTalk/DependencyInjection/MuseTalkMediaServiceExtensions.cs),
and covered by fake-HTTP tests in
[`MuseTalkTalkingAvatarClientTests`](../../Lari/Lari.AI.Providers.MuseTalk.Tests/MuseTalkTalkingAvatarClientTests.cs).
Those tests validate the client contract, not a live model or GPU service.

## Processing flow

```mermaid
sequenceDiagram
    participant Caller
    participant Provider as Tenant-aware provider
    participant Client as MuseTalk .NET client
    participant Service as Operator-hosted HTTP service
    participant GPU as Service-owned GPU queue
    Caller->>Provider: Resolve musetalk-media and submit request
    Provider->>Client: Build client with host endpoint and tenant limits
    Client->>Client: Validate materialized image/video and audio bytes
    Client->>Service: POST /v1/talking-avatar/jobs (multipart)
    Service->>GPU: Queue serialized inference
    Service-->>Client: 202 job_id, duration_seconds, fps
    Client-->>Caller: GenerationJobHandle
    Caller->>Client: GET status using persisted handle
    Client->>Service: GET /v1/jobs/{jobId}
    Service-->>Client: state, progress, stage, errors
    Caller->>Client: Fetch completed result
    Client->>Service: GET /v1/jobs/{jobId}/result
    Service-->>Client: MP4 bytes
    Client->>Client: Enforce size cap and MP4 signature
    Client-->>Caller: GeneratedTalkingAvatar and duration usage
```

The handle is stateless and can be persisted by the caller. A new client can
resume status checks or fetch a result after the original process restarts. The
provider itself does not persist media assets; the application stores the
result and associates it with its own asset/job records.

## Request contract and limits

The service accepts one visual source and one speech source, but this adapter
supports only materialized bytes:

- an image (`image/jpeg`, `image/png` or `image/webp`) **or** a video
  (`video/mp4`, `video/quicktime`, `video/webm` or `video/x-matroska`);
- audio bytes (`audio/mpeg`, `audio/mp3`, `audio/wav`, `audio/x-wav`,
  `audio/mp4`, `audio/aac`, `audio/ogg`, `audio/flac` or `audio/x-flac`).

Image/video/audio URLs, script-only speech, `AudioUri`, and `ScriptText` are
refused before the network call. Use an approved audio asset. If supplied,
`DurationSeconds` must be between 1 and the configured `MaxDurationSeconds`
(default 30). The optional `AspectRatio` is sent as `aspect_ratio`. The service
accepts `1:1`, `4:5`, `9:16`, `16:9`, `3:4`, and `4:3`. When supplied, it
center-crops the visual reference to that ratio and scales it within the
configured longest-edge limit before inference. The resulting MP4 retains the
requested ratio. When omitted, the service preserves the reference ratio and
applies only the longest-edge limit. The request `Prompt`, `VoiceProfileId`,
`Resolution`, `Fit`, `Background`, `AvatarId`, `Engine`, `Expressiveness`, and
`GenerateCaptions` fields are not sent to the service.

The client accepts only `1:1`, `4:5`, `9:16`, `16:9`, `3:4`, and `4:3` for
`AspectRatio`. Any other nonblank value is rejected before the request is sent.

The combined visual and audio bytes must not exceed `MaxInputBytes` (default
100,000,000 bytes); each individual input is also checked against this limit.
The result is capped at `MaxResultBytes` (default 500,000,000 bytes), checked
from `Content-Length` when present and again after reading. The returned bytes
must have an MP4 `ftyp` signature. Usage reports the duration returned by the
service when available; token counts and monetary cost are not supplied.

## Local service HTTP contract

The current client calls these relative routes beneath `BaseUrl`:

| Request | Body/result | Client behavior |
| --- | --- | --- |
| `POST /v1/talking-avatar/jobs` | Multipart fields `reference_image` or `reference_video`, `audio`, `model_id`, `fps`, optional `duration_seconds`, and optional `aspect_ratio`; success returns a canonical UUID `job_id`, duration and FPS. | Adds `Idempotency-Key` when the caller supplied one. Adds a Bearer token when the host configured `ApiKey`. |
| `GET /v1/jobs/{jobId}` | JSON status with optional `progress`, `stage`, `error_code`, `error_message`, `duration_seconds`, and `fps`. | `completed` maps to `Completed`; `failed` and `cancelled` map to `Failed`; other states map to `InProgress`. |
| `GET /v1/jobs/{jobId}/result` | MP4 response body. | Requires the job to be completed; checks size and MP4 signature. |
| `POST /v1/jobs/{jobId}/cancel` | No response body is required. | A `404` is treated as already absent; other non-success responses fail. |
| `DELETE /v1/jobs/{jobId}` | `204` when the job was deleted, `404` when it is unknown, `409` while it is active. | `204` and `404` return `Deleted`; `409` returns `JobActive`; other non-success responses fail. |

This route contract is what the adapter implements; it is not claimed to be a
standard MuseTalk upstream API. A service must implement the same job protocol
and serialize inference at the GPU boundary. Unknown job states map
to `InProgress`, so service and adapter versions should be deployed together.

## Registration and configuration

```csharp
services.AddMuseTalk();
```

The registration contributes module id `musetalk-media` and an
`ITalkingAvatarGenerationClientFactory`. `BaseUrl`, credentials, model id and
byte limits are host-owned. Tenant module configuration can tune only the
declared request limits.

| Setting | Default | Owner and behavior |
| --- | --- | --- |
The host options are read from `Modules:musetalk-media:{name}` first, then from `Lari:Providers:MuseTalk:{name}`. The Configure dialog shows `BaseUrl`, `ApiKey`, `MaxInputBytes` and `MaxResultBytes` read-only with the host value.

| `Lari:Providers:MuseTalk:BaseUrl` | `http://127.0.0.1:8091` | Host only. Must be an absolute `http` or `https` URL. Also accepts `LARI_MUSETALK_BASE_URL`. |
| `Lari:Providers:MuseTalk:ApiKey` | Empty | Host only, optional Bearer credential. Also accepts `LARI_MUSETALK_API_KEY`. |
| `Lari:Providers:MuseTalk:TimeoutSeconds` | `3600` | Host default; each HTTP request has a linked timeout, and a tenant module value overrides it when positive. |
| `Lari:Providers:MuseTalk:PollIntervalSeconds` | `3` | Host default; a tenant module value overrides the synchronous poll interval when positive. |
| `Lari:Providers:MuseTalk:MaxDurationSeconds` | `30` | Host default; a tenant module value overrides this request-validation limit when positive. |
| `Lari:Providers:MuseTalk:FramesPerSecond` | `25` | Host default; a tenant module value overrides it when positive. It is sent with every job and used by the service for still-image references. It must be from 15 to 30, the range of the service; another value (also a request `FramesPerSecond`) is refused with `ArgumentException` before anything is sent. |
| `Lari:Providers:MuseTalk:MaxInputBytes` | `100000000` | Host only; combined and per-file upload ceiling. |
| `Lari:Providers:MuseTalk:MaxResultBytes` | `500000000` | Host only; maximum downloaded result size. |
| `ModelId` | `musetalk-1.5` | Host option. The built-in configuration binder does not read it from a module parameter or configuration key. |

The `TimeoutSeconds`, `PollIntervalSeconds`, `MaxDurationSeconds`, and
`FramesPerSecond` module parameters are declared by `AddMuseTalk` under
`Modules:musetalk-media:*`. `BaseUrl` and `ApiKey` are deliberately not tenant
parameters, so a tenant cannot redirect the service or choose its credential.

The tenant values are checked for positivity, but the current factory does not
clamp them to the host values; the host values are defaults, not enforced
ceilings. `TimeoutSeconds` is applied separately to each HTTP exchange. The convenience
`GenerateAsync` method derives a maximum number of status polls from this value
and the poll interval, but it does not enforce one overall wall-clock deadline;
each status request can consume its own timeout. Callers that need strict
end-to-end deadlines should use `SubmitAsync` and poll under their own deadline.

## Errors and cancellation

`MuseTalkException` exposes `ErrorCode`, `Retryable`, and an optional provider
request id. When the service answers with an `error_code` (`{"detail":{"error_code":...}}`), that code is the `ErrorCode`,
for example `invalid_fps`, `duration_limit` or `unauthorized`. A job that failed with `gpu_busy` or `gpu_unavailable` is
retryable: submitting again with the same idempotency key starts a new job once the earlier one failed or was cancelled,
and returns the existing job while it is queued, running or completed. Important client-generated codes include `timeout`,
`service_unavailable`, `gpu_unavailable` (HTTP 503), `service_error`,
`job_still_processing`, `result_too_large`, `invalid_result`, and
`invalid_service_response`. HTTP 408, 429, 502, 503 and 504 are marked
retryable by the normal request path; callers should use the job handle to
reconcile an accepted job rather than blindly submitting a second generation.
Caller-requested cancellation is propagated through the request token.

`CancelAsync` is best effort. A service may finish concurrently with the
cancellation request; check the job status before treating it as cancelled.
Cancelling the caller's token only stops its current HTTP request or polling;
the client does not automatically call the service's `/cancel` route. The
adapter maps a service `cancelled` state to `GenerationJobState.Failed`
with failure code `cancelled`.

## Deleting a job

The client implements the optional `IDeletableGenerationClient`, so a caller can
remove a finished job, its result included, instead of waiting for the service to
expire it:

```csharp
var result = await client.GetResultAsync(handle, cancellationToken);
// Store the video first: after the deletion it cannot be downloaded again.
if (client is IDeletableGenerationClient deletable
    && await deletable.DeleteAsync(handle, cancellationToken) == GenerationJobDeletion.JobActive)
{
    // The job has not ended: nothing was deleted. Try again later.
}
```

The client never deletes on its own: neither `GetResultAsync` nor
`GenerateAsync` removes the job, so a failed download or a failed save can be
retried. A job that is already gone counts as `Deleted`, so the call can be
repeated. A job that is still active returns `JobActive`; cancel it or wait for
it to end, then delete again. A cancelled job can stay active for a short time
while the service stops its processes. Any other failure status, a timeout or an
unreachable service throws `MuseTalkException`. A service without the `DELETE`
route answers with a failure status, which throws as well.

`GenerateAsync` returns no handle, only the job id in the result
(`ProviderRequestId`); callers that intend to delete jobs should use
`SubmitAsync` and keep the handle.

## Test scope

The provider tests use a fake `HttpMessageHandler` to cover multipart submission,
resume/download, cancellation, deletion, input rejection and the retryable GPU-unavailable
mapping. They do not verify CUDA, MuseTalk model loading, GPU memory use, visual
identity, lip-sync quality, the FastAPI worker queue, or the actual service
routes. Those are deployment-level checks for the operator-hosted service.
