← [Providers](index.md) · [Documentation home](../README.md)

# ComfyUI (`Lari.AI.Providers.ComfyUi`)

The package adds local image generation for the module `comfyui-media`. It talks over HTTP to a ComfyUI server that you run yourself (on your own GPU, so there is no per-image cost, although GPU, energy and operations are not free). It references `Lari.AI.Core` only and uses a plain `HttpClient`.

The factory is an `IImageGenerationClientFactory`, the same port Pollinations uses, so `TenantAwareImageGenerationClientProvider` resolves the client per tenant with the usual module gate and parameters. The client implements `IImageGenerationClient`, `IImageEditingClient` and the restart-safe `IAsyncGenerationClient<ImageGenerationRequest, ImageGenerationResult>`.

What the package is not:

- It does not embed, start, download or redistribute ComfyUI. ComfyUI is GPL-3.0 software that you run as a separate process; this package only speaks HTTP to it. That is the usual understanding for a separate process, not legal advice.
- It does not send a graph that comes from a caller. Only the operator-approved template is sent (see below).
- It does not do identity work (no IP-Adapter or PuLID). It supports generic img2img with one reference only, and one operator-trained LoRA adapter per request (see [Persona LoRA adapter](#persona-lora-adapter)).
- It does not support Comfy Cloud, which is a paid service with a different authentication.

> The routes and output fields follow the official ComfyUI documentation. The behaviors marked **inferred** below are implemented defensively and are not covered by the documentation; the opt-in live test can check them against a real server.

## Security model

ComfyUI has no authentication of its own, and a ComfyUI server can run arbitrary graphs and custom nodes, which is a remote-code-execution surface. So:

- Run it on loopback or a private network, behind a reverse proxy that requires `Authorization: Bearer <token>`. The package sends the token in that header on every call, including the image download, and never in a URL, log line or exception message (a response body that echoes it is redacted).
- Only the host operator decides which server is used. The BaseUrl must be on the host allowlist, which the factory enforces; a tenant cannot point the provider anywhere else.
- Plain `http` is accepted only for loopback and private hosts (`localhost`, `127.0.0.0/8`, `::1`, `10/8`, `172.16/12`, `192.168/16`, `fc00::/7`, `.local` names and single-label names). Link-local, carrier-grade NAT and cloud metadata addresses (`169.254.0.0/16`, `100.64.0.0/10` which holds the Alibaba metadata address `100.100.100.200`, `fe80::/10`, `fd00:ec2::254`, well-known metadata names) are always refused, over http and https. An IPv6 literal that embeds an IPv4 address (IPv4-mapped `::ffff:`, NAT64 `64:ff9b::/96`, 6to4 `2002::/16`, Teredo, ISATAP and IPv4-compatible forms) is judged by the IPv4 address it carries. A `localhost` style name is accepted only when it is on the allowlist by its own name: the allowlist compares scheme, host, port and path exactly, so listing `127.0.0.1` does not allow `localhost`. **Breaking:** `100.64.0.0/10` was accepted as private before; a Tailscale or carrier-grade NAT address is now refused. The BaseUrl may not carry credentials, a query or a fragment. A host name is checked by name only, with no DNS lookup, so keep a network policy or firewall in front of the server as the second barrier.
- The named `HttpClient` does not follow redirects, and a redirect answer is an error.

## Host policy (operator only)

These rules live in host configuration under `Lari:Providers:ComfyUi` and are not module parameters, so a tenant cannot widen them.

| Key | Default | Meaning |
| --- | --- | --- |
| `AllowedBaseUrls` | none | Servers the provider may use (comma-separated or indexed children), compared by scheme, host, port and path prefix. The value pinned in `Modules:comfyui-media:BaseUrl` is allowed implicitly. With no entry and no pinned value every BaseUrl is refused. |
| `AllowedClassTypes` | `CheckpointLoaderSimple`, `CLIPTextEncode`, `EmptyLatentImage`, `EmptySD3LatentImage`, `LoadImage`, `ImageScale`, `LoraLoader`, `VAEEncode`, `KSampler`, `VAEDecode`, `SaveImage` | `class_type` values a template may use. No custom node is allowed unless you add it after review. Removing `LoraLoader` turns the persona LoRA adapter off. |
| `AllowedCheckpoints` | none | Checkpoint file names a template or the `Checkpoint` parameter may use. Empty means none. Add a name only with its license on record (for example FLUX.1 schnell is Apache-2.0 and SDXL is OpenRAIL++-M; FLUX.1 dev is non-commercial and stays out until a legal review). |
| `MaxTemplateBytes` | 65536 | Largest template. |
| `MaxPixels` | 2097152 | Largest width times height. |
| `MaxImageCount` | 4 | Largest number of images per request. |
| `MaxSamplerNodes` | 4 | Largest number of sampler nodes (a `steps` input or a class with `Sampler` in its name) in a template. |
| `MaxSaveNodes` | 4 | Largest number of nodes whose class starts with `Save`. |
| `MaxLatentNodes` | 4 | Largest number of nodes with a `width`, `height` or `batch_size` input. |
| `MaxTotalSteps` | 300 | Largest sum of the sampler `steps` of one rendered job. |
| `MaxTimeoutSeconds` | 1800 | Ceiling of the tenant `TimeoutSeconds`. |
| `MaxConcurrency` | 4 | Size of the per-host semaphore (all tenants of this process) and ceiling of the tenant `MaxConcurrency`. |
| `MaxQueueDepth` | 100 | Ceiling of the tenant `MaxQueueDepth`. |
| `MaxDownloadBytes` | 100000000 | Ceiling of the tenant `MaxDownloadBytes`. |
| `MaxReferenceBytes` | 20000000 | Maximum materialized reference size; also capped by the local ComfyUI upload extension. |
| `MaxReferencePixels` | 16777216 | Maximum reference image pixels; also enforced by the local ComfyUI upload extension. |
| `AllowInterrupt` | `false` | Lets cancellation call `POST /interrupt` for a running job (see Cancellation). |

The module `BaseUrl` can be pinned in host configuration (`Modules:comfyui-media:BaseUrl`), and host values always win over tenant values, so the operator normally pins it.

## Module parameters

| Parameter | Required | Secret | Default | Meaning |
| --- | --- | --- | --- | --- |
| `BaseUrl` | yes | no | none | ComfyUI server or proxy URL; must be on the host allowlist. |
| `AuthToken` | no | yes | none | Bearer token of the proxy. Store it by secret name in your vault; it needs an encryption service to be stored per tenant. |
| `WorkflowTemplate` | yes | no | none | Workflow in the ComfyUI API format with placeholders (below). |
| `ImageToImageWorkflowTemplate` | no | no | empty | Separate approved graph for img2img; must use `{{reference_image_1}}` in `LoadImage.image` and `{{denoise}}` in `KSampler.denoise`. |
| `ImageToImageDenoise` | no | no | `0.45` | Denoise strength from 0 through 1 for img2img. |
| `Checkpoint` | no | no | none | File name for the `{{checkpoint}}` placeholder; must be on the host allowlist. |
| `Width`, `Height` | no | no | `1024`, `1024` | Default size when a request names no aspect ratio. |
| `Steps`, `Cfg`, `Sampler` | no | no | `20`, `7`, `euler` | Values for `{{steps}}`, `{{cfg}}`, `{{sampler}}`. |
| `NegativePrompt` | no | no | empty | Text for `{{negative}}`. |
| `AspectRatioSizes` | no | no | `16:9=1344x768,9:16=768x1344,1:1=1024x1024` | Native sizes by ratio. |
| `TimeoutSeconds` | no | no | `180` | Deadline of one job (ceiling `MaxTimeoutSeconds`). |
| `PollIntervalSeconds` | no | no | `1.5` | Seconds between history checks, clamped to 1 to 2. |
| `MaxQueueDepth` | no | no | `5` | Running plus pending jobs at which a new job is refused (ceiling: host `MaxQueueDepth`). |
| `MaxDownloadBytes` | no | no | `25000000` | Largest image downloaded (ceiling: host `MaxDownloadBytes`). |
| `MaxConcurrency` | no | no | `1` | Jobs of this tenant in flight against one host; it can only lower the host limit (ceiling: host `MaxConcurrency`). |
| `TenantId` | no | no | none | Not a module parameter: the runtime may put the tenant id in the configuration it hands to the factory. It scopes the prompt ids (below); without it the scope is derived from a hash of the BaseUrl, the token and the template. |

A tenant can lower the limits but never raise them past the host ceilings. The size of the per-host semaphore comes from the host policy, not from the first client that touches the host; each tenant also holds its own smaller limit under its own key, so one tenant cannot use every slot of the host.

## The workflow template

Export a workflow from ComfyUI with "Save (API Format)", then replace the values you want to control with typed placeholders. A text placeholder becomes a JSON string and a number placeholder becomes a JSON number: the engine replaces values inside the parsed JSON tree and never edits the JSON text, so a prompt cannot change the structure of the graph.

| Placeholder | Fills the input | Type |
| --- | --- | --- |
| `{{prompt}}` (required) | any text input that is not a file name; may be embedded in a longer text | text |
| `{{negative}}` | same as `{{prompt}}` | text |
| `{{seed}}` | `seed` or `noise_seed` | number, random per job |
| `{{width}}`, `{{height}}` | `width`, `height` | number |
| `{{checkpoint}}` | `ckpt_name` | file name |
| `{{count}}` | `batch_size` | number |
| `{{steps}}`, `{{cfg}}`, `{{sampler}}` | `steps`, `cfg`, `sampler_name` | number, number, name |
| `{{reference_image_1}}` | only `LoadImage.image` in the img2img template | server-generated file name |
| `{{denoise}}` | only `KSampler.denoise` in the img2img template | number from 0 through 1 |

The typed placeholders must be the whole value of their input. `{{steps}}`, `{{cfg}}` and `{{sampler}}` are an addition to the minimal set; whether the marker set fits real FLUX and SDXL exports is still to be checked against a real server.

A template that breaks a rule fails with a permanent `ComfyUiException` (`InvalidWorkflow`) when the client is created, before anything is sent:

- larger than `MaxTemplateBytes`, not a JSON object, more than 200 nodes, or without a `SaveImage` node or the `{{prompt}}` placeholder;
- a node whose `class_type` is not on the allowlist, or without `class_type` and `inputs`;
- an input that is not a literal, a link to an existing node (`["id", index]`) or null;
- literal numbers out of range (steps 1 to 150, cfg 0 to 30, denoise 0 to 1, batch size within `MaxImageCount`, width and height multiples of 8 between 64 and 4096, non-negative seed);
- a literal checkpoint that is not on the allowlist, or a file-like input (`*_name`, `*_path`, `filename_prefix`, `image`, ...) that is rooted, has `..`, a backslash, a colon or control characters;
- an unknown or malformed placeholder, a typed placeholder in the wrong input, or a text placeholder in a file or typed input.

At parse time and again at render time the template is checked as a whole, with the literal values and the substituted ones together: width and height multiples of 8, every latent node within `MaxPixels` (a literal side and a substituted side are multiplied), the sum of width times height times batch over the latent nodes within `MaxPixels` times `MaxImageCount`, the node counts above, the sum of the sampler steps within `MaxTotalSteps`, the checkpoint on the allowlist, count, steps, cfg and sampler in range, and a prompt that is not blank, at most 4000 characters and has no control characters.

A request that names an aspect ratio gets the size from `AspectRatioSizes`. A ratio without an entry is refused with `ArgumentException`, never approximated, and so is a ratio when the template has no `{{width}}` and `{{height}}`. `OutputFormat` may be empty or `png`. `Count` above 1 needs `{{count}}` in the template. Img2img accepts one materialized PNG, JPEG or WebP reference and generates one output.

### Image-to-image scope

Img2img uses its own tenant-configured workflow, separate from the text-to-image template. The supported built-in graph is `LoadImage` → `ImageScale` → `VAEEncode` → `KSampler` (`denoise`) → `VAEDecode` → `SaveImage`. Both typed markers are required; `{{reference_image_1}}` is accepted only on `LoadImage.image` and `{{denoise}}` only on `KSampler.denoise`. The provider verifies the reference's actual PNG/JPEG/WebP signature, MIME type, byte size and dimensions before any network call. It uploads to the local Lari.AI extension as `lari_ref_<prompt-id>.<ext>`, submits the graph, then deletes that exact input on terminal success, failure or cancellation. The extension uses a private input directory, refuses deletion while its job is active, and reaps inactive orphan files after 24 hours. Invalid templates, denoise settings and references are rejected before the queue or upload endpoint is called. Inpainting masks and more than one reference per request are not supported.

Generic img2img and the one-image `IImageEditingClient` path are available when the host or tenant routes image generation to `comfyui-media`. The package has no identity handling beyond the LoRA adapter below, and it does not transfer images to a hosted service or publish them; a host that must keep identity requests away from this provider has to enforce that in its own routing.

### Persona LoRA adapter

`ImageGenerationRequest.ModelAdapters` (a list of `ImageModelAdapter(ModelId, ModelStrength, ClipStrength)` in Core) lets a caller ask for one trained LoRA adapter. The provider supports exactly one adapter per request and inserts a `LoraLoader` node into the rendered graph; it never takes a graph from the caller. The rules, all checked before anything is queued:

- `ModelId` must match `lora:<64 hex characters>`; the loaded file is `lari/<hex lower case>.safetensors` in the ComfyUI `loras` folder, which the operator provisions. Any other id fails with `InvalidWorkflow`.
- `LoraLoader` must be on the host `AllowedClassTypes` (it is by default).
- `ModelStrength` and `ClipStrength` must be finite and between 0 and 2.
- The template must contain exactly one `CheckpointLoaderSimple` whose MODEL and CLIP outputs feed the graph, and no `LoraLoader` of its own (an automatic insertion would be ambiguous). The rendered graph still has to stay within the 200 node limit.

## Flow

1. For img2img, check the reference limits and render the full graph locally before any request.
2. Check the queue (`GET /queue`). With `MaxQueueDepth` or more jobs the call fails with a transient `QueueFull` error and nothing is queued.
3. For img2img, upload one image to `POST /lari/references/{prompt_id}`. The extension assigns the only filename the workflow can load.
4. Submit once: `POST /prompt` with the graph, an own `client_id` and an own `prompt_id`.
5. Poll `GET /history/{prompt_id}` every `PollIntervalSeconds` until the deadline. While the history is empty the queue is read too: a job that is in neither the queue nor the history on two polls in a row fails with `JobLost` instead of polling to the deadline.
6. Download the first `Count` images of type `output` from `GET /view`, built from the configured BaseUrl. Fewer images than requested is an `InvalidOutput` error (with the `Handle`), not a partial result.
7. Delete the img2img input with `DELETE /lari/references/{prompt_id}` after a terminal outcome. Return the bytes in `GeneratedImage` with the media type read from the file signature. `Usage` is null: the image has no per-image price.

The call holds one slot of the per-host semaphore and one of the tenant's own limit from the first step to the last. One deadline (`TimeoutSeconds`) covers the whole call: the wait for a slot, the queue check, the submit, every poll and every download, on top of the timeout of each HTTP call other than the download (`ComfyUiOptions.RequestTimeoutSeconds`, default 30, clamped to 1 to 300; it is not a module parameter). When the deadline passes or the caller cancels after the job was submitted, the client removes the job from the queue (`CancelAsync`, best effort) before it releases the slot, and then throws the `Timeout` error with the `Handle`.

### Download rules

The URL is built from the BaseUrl, the file name, the subfolder and the fixed type `output`; a URL in a response is never followed and a redirect is refused. The file name must be a plain name (no `/`, `\`, `:` or `..`), the subfolder a relative path without empty or dot segments, and the type exactly `output` (`temp` and `input` are never downloaded). The body is read with a byte cap (`MaxDownloadBytes`) while streaming and must start like a PNG, JPEG or WebP image.

### Restart safety

Use the restart-safe calls when the process can stop mid-job:

```csharp
var client = (ComfyUiImageGenerationClient)await provider.GetClientAsync("comfyui-media", tenantId, ct);
GenerationJobHandle handle = await client.SubmitAsync(request, idempotencyKey: "post-123-hero", ct);
// persist the handle at once, then poll:
GenerationJobStatus status = await client.GetStatusAsync(handle, ct);
ImageGenerationResult result = await client.GetResultAsync(handle, ct);
```

The handle's `ProviderRequestId` is the ComfyUI `prompt_id`, a canonical UUID required by the server. The durable handle also carries a 128-bit fingerprint of the server and tenant scope; a client refuses a handle from another scope before making a request. With an `idempotencyKey`, the UUID is derived from the key, the server and the scope, so different scopes derive different IDs. `SubmitAsync` goes through the concurrency gate and, for a keyed submit, takes an in-process lock on the prompt id: concurrent submits with the same key are serialized and the second one finds the job the first queued, so the key never causes two `POST /prompt`. It first looks the id up in the history and the queue, so a second call after a crash returns the same handle instead of generating again. **Breaking:** handles created by earlier builds without the scope fingerprint are refused by `GetStatusAsync`, `GetResultAsync` and `CancelAsync`. `POST /prompt` itself is never retried. When a one-shot `GenerateAsync` hits the deadline, or a submit fails in a way that may have been accepted (a timeout, a 500, 502 or 504 answer, a dropped connection), the `ComfyUiException` has `IsOutcomeUnknown = true` and `Handle` set: reconcile with `GetStatusAsync` instead of submitting again.

### Cancellation

`CancelAsync(handle)` reads `GET /queue` and then:

| Situation | Action | `ComfyUiCancelOutcome` |
| --- | --- | --- |
| the job is pending | `POST /queue` with `delete` naming only that prompt id | `RemovedFromQueue` |
| the job is running, `AllowInterrupt` is on and the queue shows it as the only running item (read again right before) | `POST /interrupt` with the prompt id | `Interrupted` |
| the job is running and `AllowInterrupt` is off, or another job runs too | nothing | `RunningNotInterrupted` |
| the job is in the history | nothing | `AlreadyFinished` |
| the server does not list the job | nothing | `NotFound` |

A job the server does not list as running is never interrupted, because the running job could belong to someone else. **Inferred:** whether `POST /interrupt` accepts a prompt id and stops only that job, and whether the delete body shape is right. The queue is read twice and the interrupt is sent only if the job is still the single running item. A residual race remains and cannot be closed from the client: `POST /interrupt` may ignore the prompt id and stop whatever runs, so between the second read and the interrupt the job may finish and another may start. For that reason interrupting is off by default.

## Errors

All failures are `ComfyUiException` (an `HttpRequestException`) with `Category`, `StatusCode`, `IsTransient`, `IsOutcomeUnknown` and, when a job was already submitted, `Handle`.

| Cause | `Category` | Transient |
| --- | --- | --- |
| 400, other 4xx, node errors, invalid template | `InvalidWorkflow` | no |
| 401, 403 | `Unauthorized` | no |
| 404 (route or file) | `NotFound` | no |
| queue at `MaxQueueDepth`, no concurrency slot in time | `QueueFull` | yes |
| connection refused, 408, 429, 502, 503, 504 | `Unavailable` | yes |
| deadline passed | `Timeout` (`IsOutcomeUnknown`) | yes |
| the job is in neither the queue nor the history | `JobLost` | no |
| 500 or an answer that cannot be classified | `Unknown` | yes |
| job ran and failed (`status_str` is `error`) | `ExecutionFailed` | no |
| job ran out of GPU memory (message contains "out of memory") | `Unavailable` | yes |
| output missing, not an image, over the cap, unsafe name | `InvalidOutput` | no |
| a redirect answer | `RedirectRefused` | no |
| the uploaded reference could not be confirmed deleted | `ReferenceCleanupFailed` | no |

Reads (queue, history, download) are retried twice with a short exponential delay when the failure is transient. Writes are never retried. A message holds the status, the category and a short bounded detail: the error type and message and, for each node error, only the error type. Prompt text, input values and the token are never copied into a message. The token is removed before a detail is cut to its length, and any prefix of it of eight or more characters is removed too, so a cut-off echo cannot leak.

**Inferred:** the schema of ComfyUI error bodies (`error`, `node_errors`), the shape of failed jobs in the history (`status_str`, `execution_error` messages) and the queue item layout are inferred; the readers are defensive and treat anything unexpected as "not finished" or as a bounded error. Out-of-memory classification by message text is a heuristic.

## Registration

```csharp
services.AddComfyUi();
```

The call registers the descriptor `comfyui-media`, the host policy, the per-host concurrency gate and the `IImageGenerationClientFactory`. The public `ComfyUiImageGenerationClient` constructor enforces the BaseUrl allowlist itself (it throws a `LariException` of category invalid request for a server that is not listed), so a client built by hand cannot bypass the factory. Enable the module per tenant and set both workflow templates through the module administration API. Pin `Modules:comfyui-media:BaseUrl` (and the secret by name) in host configuration.
## Tests

The package tests run on recorded fixtures and a scripted fake server (`FakeHttpMessageHandler`); they need no network, no GPU and no credential. A live contract test is opt-in: set `LARI_TEST_LIVE_COMFYUI=1`, `LARI_TEST_LIVE_COMFYUI_BASE_URL`, `LARI_TEST_LIVE_COMFYUI_WORKFLOW_FILE` and `LARI_TEST_LIVE_COMFYUI_CHECKPOINT` for text-to-image. For img2img, also set `LARI_TEST_LIVE_COMFYUI_REFERENCE_FILE`; the fixture supplies the two approved workflow graphs. `LARI_TEST_LIVE_COMFYUI_PROMPT`, `LARI_TEST_LIVE_COMFYUI_API_KEY` (proxy token), `LARI_TEST_LIVE_COMFYUI_CLASS_TYPES` and `LARI_TEST_LIVE_COMFYUI_MAX_SECONDS` are optional. Both live cases are skipped by default and in CI.
