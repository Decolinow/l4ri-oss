← [Providers](index.md) · [Documentation home](../README.md)

# Google Gemini (`Lari.AI.Providers.GoogleGemini`)

The package talks to the **Gemini API** (`generativelanguage.googleapis.com`) with an **API key** from Google AI Studio. It references `Lari.AI.Core` only and uses a plain `HttpClient`; there is no vendor SDK. It registers two modules:

| Module | Registration | Port | What it does |
| --- | --- | --- | --- |
| `google-gemini` | `services.AddGoogleGeminiChat()` | `IChatClientFactory`, `IEmbeddingGeneratorFactory` | Chat (`generateContent` and streaming), tools, structured output, thinking, multimodal input, embeddings |
| `google-gemini-media` | `services.AddGoogleGeminiMedia()` | `IImageGenerationClientFactory`, `IVideoGenerationClientFactory`, `ISpeechSynthesisClientFactory` | Image (Nano Banana), video (Gemini Omni) and text to speech |

`services.AddGoogleGemini()` registers both. The community API host (`Lari.AI.Api`) registers `google-gemini` (as it does Anthropic); a tenant turns the module on and enters its key under Admin, Modules. The two modules are independent: the tenant enters the API key in each module it enables (the key is stored encrypted per module and is not shared between them).

## Two Google paths

Google offers Gemini through two services with different credentials. Lari.AI has an adapter for each.

| | Gemini API with an API key (this package) | Vertex AI (`Lari.AI.Providers.Google`) |
| --- | --- | --- |
| Endpoint | `generativelanguage.googleapis.com` | `{location}-aiplatform.googleapis.com` |
| Credential | API key (AI Studio), stored per tenant as a secret | Application Default Credentials / service account of the host |
| Chat and agents | yes, module `google-gemini` | yes, module `google` |
| Embeddings | yes, `gemini-embedding-001` and `gemini-embedding-2` | yes, `text-embedding-005` |
| Image | Nano Banana, module `google-gemini-media` | Imagen, module `google-media` |
| Speech | Gemini TTS, module `google-gemini-media` | no speech client |
| Video | Gemini Omni, module `google-gemini-media` | Veo, module `google-media` |
| SDK | none (plain HTTP) | Google Cloud SDK (gRPC) |
| Billing | AI Studio project (credits, prepaid or postpaid) | Google Cloud billing account |
| Data use | free tier: used to improve Google products; paid tier: not | Cloud terms |
| Pick it when | you have AI Studio credits, want the quickest start or a per-tenant key | you run on Google Cloud, need regions, VPC controls or negotiated terms |

Both register different module names, so a host can enable both and each agent chooses (`ChatClientName` `google-gemini` or `google`). Prices are catalogued separately (`google-gemini` and `vertex-ai`); the Gemini API list prices differ from Vertex.

## Chat and embeddings (module `google-gemini`)

Register with `services.AddGoogleGeminiChat()` and select it with `DefaultAgent:ChatClientName=google-gemini` or per agent. Tenant setup in the admin console: Modules, enable `google-gemini`, paste the **API key** of a project with billing enabled, optionally pick the default model (the list comes from your key), save. The model field of the agent editor lists the models your key can use (`GET /api/admin/modules/google-gemini/model-options`).

**Free-tier data use.** A free-tier key (no billing on the project) lets Google use prompts and answers to improve its products. Use the key of a paid project (credits count as paid) for anything that is not public test data. The module cannot tell which tier a key has.

### Parameters

| Parameter | Required | Secret | Default | Meaning |
| --- | --- | --- | --- | --- |
| `ApiKey` | yes | yes | none | Gemini API key. Sent only as the `x-goog-api-key` header. |
| `ModelId` | no | no | `gemini-3.5-flash-lite` | Default chat model (agents override it). Options come from the live model list; a custom id is accepted. |
| `EmbedModel` | no | no | `gemini-embedding-2` | Embedding model: `gemini-embedding-001` (text, task type) or `gemini-embedding-2` (multimodal; its vectors are not compatible with `-001`). |
| `EmbedDimensions` | no | no | model default (3072) | Output size, 128 to 3072. `gemini-embedding-001` output is normalized by the adapter when cut. It must match the vector store. |
| `BaseUrl` | no | no | `https://generativelanguage.googleapis.com` | Must be https on a host of the host policy `AllowedBaseHosts` (shared with the media module). |
| `ChatTimeoutSeconds` | no | no | `300` | Deadline of one call, retries and a whole stream included. Lowered to the host ceiling `MaxTimeoutSeconds`. |
| `StreamIdleTimeoutSeconds` | no | no | `120` | Seconds without a received line after which a stream is abandoned. `0` disables. |
| `MaxRetries` | no | no | `2` | Retries after a `429` or `5xx`, honoring `Retry-After` up to the host ceiling `MaxRetryAfterSeconds` (a longer wait is not slept: the call fails with `RateLimited` and the delay on `RetryAfter`). A stream is retried only before its first byte. |
| `DefaultThinkingLevel` | no | no | none | `minimal`, `low`, `medium` or `high`. The thinking level used when the agent sets no reasoning effort (`minimal` is mapped to effort `None`). Agent overridable. |
| `RetryBaseDelaySeconds` | no | no | `2` | Base of the exponential delay when no `Retry-After` is sent. |
| `ModelCatalogCacheMinutes` | no | no | `10` | Model list cache per credential; `0` disables. |

`ChatTimeoutSeconds` and `MaxRetries` (ceiling: an agent can only lower them) and `DefaultThinkingLevel` are agent overridable (see [Provider settings per agent](index.md#provider-settings-per-agent)). The key, the base URL and the model options are not.

The host policy (`Lari:Providers:GoogleGemini`, see "Host policy" below) is shared with the media module.

### Default model

`gemini-3.5-flash-lite`: stable (not preview), the model Google's model page recommends for new projects that want a cheap model, USD 0.30 input and 2.50 output per 1M tokens (see [token pricing](token-pricing.md)). `gemini-3.1-flash-lite` (0.25 / 1.50) is the cheaper stable alternative; `gemini-2.5-flash-lite` is cheaper still but is limited to projects that used the 2.5 models before. Google announces price changes for `gemini-4-argon` and `gemini-4-carbon` (2026-12-01) and for `gemini-3.6-flash` and `gemini-3.8-flash` (2027-01-01); the catalog notes them.

### What the chat client does

- **Transport.** `POST /v1beta/models/{model}:generateContent` and `:streamGenerateContent?alt=sse`, key in the header, never in the URL, a log line or an error. The same host policy, redirect refusal (`redirect_refused`), connect-time destination guard and byte caps as the media module. Google calls `generateContent` a supported legacy API next to the newer Interactions API; this adapter uses `generateContent` and has no Interactions chat path.
- **Messages.** System messages become `systemInstruction`; consecutive turns of one role are merged into one turn (the answers to parallel tool calls must share one user turn).
- **Tools.** Each `AIFunctionDeclaration` becomes a `functionDeclarations` entry with its JSON Schema as `parametersJsonSchema`. `ToolMode` maps to `functionCallingConfig` (`ANY` with `allowedFunctionNames`, `NONE`). Parallel calls come back as several `FunctionCallContent`; the API's call `id` is used when sent, otherwise a unique `gemini-call-...` id is made up (and never sent back).
- **Thought signatures.** Gemini 3 and later return a signature on the first `functionCall` of a step (and on a text part after thinking) and reject the next request if it is missing. The adapter packs every signature of an answer into one `TextReasoningContent.ProtectedData` (prefix `gemini-signatures:v1:`), addressed by position (the n-th call, the last text part), because the runtime concatenates the blobs of a streamed answer and rebuilds the assistant message. On the next request the signatures go back on the right parts. History that has none (another provider, an edited turn) gets the documented value `skip_thought_signature_validator` on the first call of a message for Gemini 3 and 4 models. A signature of another provider in the same history is ignored.
- **Structured output.** A JSON `ResponseFormat` sets `responseMimeType: application/json` and, with a schema, `responseJsonSchema`. The strict flag has no counterpart (the service enforces the schema).
- **Sampling.** `temperature`, `topP`, `topK`, `maxOutputTokens`, `stopSequences`, `seed`, `presencePenalty`, `frequencyPenalty`. Gemini 3.6 Flash and later ignore temperature, topP and topK; they are sent anyway.
- **Thinking.** The agent's reasoning effort and output map to `thinkingConfig`. Gemini 2.5 takes a token budget (`None` 0, `Low` 1024, `Medium` 8192, `High` 24576; the Pro models cannot turn thinking off and use 128). Gemini 3 and later take a level (`minimal`, `low`, `medium`, `high`, `xhigh`); a level the model does not offer is replaced by the nearest one and noted as `lari.gemini.thinking_adjusted` (no `minimal` on Gemini 4 and 3.8 Flash, `xhigh` only on Gemini 4 Neon and Hydrogen, no `medium` on 3 Pro). `ReasoningOutput` `Summary` or `Full` sets `includeThoughts`, and the thought summaries come back as `TextReasoningContent`. Nothing is sent when the agent sets no reasoning.
- **Multimodal input.** `DataContent` (images, audio, PDF) is sent as `inlineData`; an http(s) `UriContent` as `fileData`. The request is capped by `MaxRequestBytes` (20 MB, inline data counts).
- **Usage.** `promptTokenCount` includes cached tokens, so `InputTokenCount` excludes them and `CachedInputTokenCount` carries them; `candidatesTokenCount` excludes thinking, so `OutputTokenCount` adds `thoughtsTokenCount` and `ReasoningTokenCount` carries it. `ModelId` of the response is the id the caller asked for, because the price lookup is by exact id; the served version (for example `gemini-3.5-flash-lite-001`) is the note `lari.gemini.model_version`. Billing finds the price through the client metadata (`google-gemini`) in the bundled catalog.
- **Finish reasons.** `STOP` is `Stop` (`ToolCalls` when the answer has calls) and `MAX_TOKENS` is `Length`. `SAFETY`, `RECITATION`, `BLOCKLIST`, `PROHIBITED_CONTENT`, `SPII` and the image variants are `ContentFilter`. A prompt refused with no candidate (`promptFeedback.blockReason`) is a `ContentFilter` finish with `lari.gemini.block_reason`. A protocol failure of the model (`MALFORMED_FUNCTION_CALL`, `MISSING_THOUGHT_SIGNATURE`, and the like) keeps its lower-cased name and is never taken for a tool call. A stream that ends with no finish reason is returned with the note `lari.gemini.stream_truncated`.
- **Errors.** Failures are `LariException`: 429 `RateLimited` (with `RetryAfter`), 5xx and 404 `ModelUnavailable`, 401, 403 and a 400 about the key `Unauthorized`, an input over the token limit `ContextLimitExceeded`, a safety 400 `InvalidRequest` (with `Data["gemini.error_code"]` `safety_blocked`; `PolicyDenied` is the framework's own policy engine and is not used for a provider refusal), everything else `ProviderError` or `InvalidRequest`. `Data["gemini.error_code"]` carries the stable code of the error table below. Cancellation by the caller is not wrapped.
- **Unknown fields** in answers are ignored; a missing field reads as absent.

### Embeddings

`GeminiEmbeddingGenerator` uses `:embedContent` for one input and `:batchEmbedContents` for several, at most 100 per call, order preserved. `gemini-embedding-001` takes `taskType`; `gemini-embedding-2` takes no task type, so the adapter writes the task as the documented text prefix. Nothing in the framework chooses the task by itself: a caller that embeds documents or search queries passes `EmbeddingGenerationOptions.AdditionalProperties["lari.embedding.task"]` = `retrieval_document` or `retrieval_query` (`GeminiEmbeddingTask`); without it the service default applies. Usage is read from `usageMetadata.promptTokenCount` when the service sends it (documented for `embedContent`; a batch answer is read the same way and summed over the batches); an answer without it is recorded as usage unavailable, which means such a call is not billed in Lari.AI.

### Model options

`google-gemini-media` also lists its models: `GET /api/admin/modules/google-gemini-media/model-options` reads the same live list and returns the image, video, speech and music models (a model that does not list its own method as `generateContent` or `embedContent` is classified by its id family); `?kind=` narrows it (see the [Admin API](../api/index.md)). `GET .../google-gemini/model-options?kind=embedding` lists the embedding models.

`GET /api/admin/modules/google-gemini/model-options` lists `GET /v1beta/models` (paged), filtered to models that support `generateContent` (and that are not media, speech, live or embedding models), cached per credential. If the call fails for a reason other than the key, a static list of current stable ids is returned; a rejected key is reported as an error. The embedding choices are a static list in the parameter; the `embedContent` filtered catalog exists in code behind the same cache but no endpoint serves it.

### Limitations and wire assumptions (chat and embeddings)

The points below follow Google's public documentation and are not confirmed by recorded responses. They are isolated in `Wire/`, so a correction is a small change.

- `parametersJsonSchema` for tool declarations (the guide shows the OpenAPI subset `parameters`).
- The thinking level and budget tables per model (taken from the Interactions guide), and the dummy signature `skip_thought_signature_validator`.
- The embedding request shape: the adapter sends `taskType` and `outputDimensionality` as top-level fields of each request, while the reference also shows an `embedContentConfig` object; Google's own pages contradict each other here, so the placement follows the documentation as the adapter reads it. The batch cap of 100 items and the missing batch usage are assumptions for the same reason. The opt-in live suite can confirm both.
- The model list: while a rejected key is remembered (one minute) the list keeps failing as unauthorized instead of falling back to the static ids, so a bad key does not look healthy in the administration console.
- Whether `id` of a call and of its answer can be left out for Gemini 3 calls. The adapter echoes the id it received, and omits it when the runtime renamed or the adapter made up the call id.
- Several thought summaries of one answer are merged by the runtime into one reasoning block; their separate signatures are kept only by position (calls, last text part).
- Context caching (`cachedContent`), grounding, code execution and the Live API are not used.

## Media (module `google-gemini-media`)

The sections from here on describe the media module: image generation and editing (Nano Banana) and video generation (Gemini Omni), with an API key.

Register it with `services.AddGoogleGeminiMedia()`. The module registers:

| Port | Factory | Client capabilities |
| --- | --- | --- |
| `IImageGenerationClientFactory` | `GeminiImageClientFactory` | `IImageGenerationClient` (generate, with reference images) and `IImageEditingClient` (reach it with `client as IImageEditingClient`) |
| `IVideoGenerationClientFactory` | `GeminiVideoClientFactory` | `IVideoGenerationClient` (text to video), `IImageToVideoGenerationClient`, and `IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>` / `IAsyncGenerationClient<VideoImageGenerationRequest, VideoGenerationResult>` (background renders, see below) |

Results report `ProviderName` `google-gemini`.

## Requirements and data handling

- **Paid-plan key only.** The image models and Gemini Omni are not part of the free tier, and the free tier uses prompts and answers to improve products. Use the key of a project with billing enabled. A key that is not allowed to use a model is answered `403` and surfaces as `unauthorized`.
- **Nothing is stored by default.** Every call sends `store=false`. With `StoreInteractions` on, the service keeps the interaction (55 days on the paid plan), which is also what background renders need. It takes two switches: the host sets `Lari:Providers:GoogleGemini:AllowStoreInteractions=true` and the tenant sets `StoreInteractions=true`. Either one alone leaves it off.
- **Minimum thinking.** `ThinkingLevel` defaults to `minimal`, because thinking tokens are billed. `default` sends no level and leaves the model default. Some models cannot turn thinking off; whether a given model accepts `minimal` follows the provider documentation (see [Wire assumptions](#wire-assumptions)).
- **Watermark.** The service marks every generated image and video with SynthID. The module reports `Watermark` `SynthID` on each result and does not detect or alter it. SynthID does not replace your own AI-content disclosure.
- **Terms.** The service has its own eligibility terms and the data may be processed in any country where Google has facilities. Whether that suits your published content is your decision, not the module's.

## Authentication and transport

The key is sent only as the `x-goog-api-key` header to the host of `BaseUrl`, never in a URL, a log line or an exception message (an answer that echoes it is redacted, including an 8 character prefix of it). `BaseUrl` must be an absolute `https` URL without credentials on a host listed in the host policy `AllowedBaseHosts` (default `generativelanguage.googleapis.com`); anything else is refused when the client is built, so a tenant cannot point the key at another server. An IP literal, `localhost` or `*.localhost` needs its own exact entry.

- A **redirect** answer is never followed (`redirect_refused`), because the key would travel with it. The `HttpClient` has `AllowAutoRedirect` off and uses `SafeMediaHttpHandler`, which also refuses a private, loopback, link-local or metadata destination at connect time. Behind a private egress proxy set `Lari:Providers:GoogleGemini:AllowPrivateDestinations=true` and enforce the destination policy at the proxy.
- Every answer is read within a byte cap (declared and streamed); a larger one is `response_too_large`.
- Interactions calls send the pinned `Api-Revision` header (parameter `ApiRevision`). The revision is never implicit.

## Module parameters

Tenant values override host values the way every module does. Only `ApiKey` is secret, and it needs an encryption service to be stored per tenant.

| Parameter | Required | Secret | Default | Meaning |
| --- | --- | --- | --- | --- |
| `ApiKey` | yes | yes | none | API key of a paid-plan project. |
| `BaseUrl` | no | no | `https://generativelanguage.googleapis.com` | API base URL; the host must be in the host policy `AllowedBaseHosts`. |
| `ApiRevision` | no | no | `2026-05-20` | Sent as `Api-Revision` with Interactions calls. Letters, digits, dot, underscore and hyphen, at most 32. |
| `ImageApi` | no | no | follows the image model | `interactions` or `generate-content`: the API surface of the image calls. Empty means `generate-content` for `gemini-3.1-flash-lite-image` (it answers "no image" through Interactions) and `interactions` for every other model. A value set here always wins. This includes a model chosen per request: with `generate-content` set, a request for `gemini-3-pro-image` calls `/v1beta/models/gemini-3-pro-image:generateContent`. |
| `ImageModel` | no | no | `gemini-nano-banana-2.1` | Image model id (letters, digits, dot, underscore, hyphen). |
| `ImageSize` | no | no | `1K` | `1K`, `2K` or `4K`. Lowered to the host ceiling `MaxImageSize`. |
| `ThinkingLevel` | no | no | `minimal` | `default`, `minimal`, `low`, `medium` or `high`. |
| `SpeechModel` | no | no | empty (client uses `gemini-3.8-flash-tts`) | Text-to-speech model id; `gemini-3.8-flash-lite-tts` is the cost-efficient variant. |
| `DefaultVoiceId` | no | no | `Kore` | Prebuilt voice name or a `voice_...` id, used when a speech request names no voice. |
| `SpeechTimeoutSeconds` | no | no | `120` | Deadline of one speech call, retries and waits included. Lowered to the host ceiling `MaxTimeoutSeconds`. |
| `VideoModel` | no | no | `gemini-omni-1.2-flash` | Video model id. |
| `VideoResolution` | no | no | `720p` | `360p`, `720p`, `1080p` or `4K` (1080p and 4K are upscaled and cost more). Lowered to the host ceiling `MaxVideoResolution`. |
| `MaxDurationSeconds` | no | no | `10` | Longest video in seconds. Lowered to the host ceiling `MaxVideoDurationSeconds`; never above 15. |
| `StoreInteractions` | no | no | `false` | Keep interactions at the service and allow background renders. Needs the host to allow it. |
| `AllowedDownloadHosts` | no | no | `generativelanguage.googleapis.com` | Comma-separated hosts a video may be downloaded from (the host itself and its subdomains). The list is host policy; this tenant value can only narrow it. |
| `MaxDownloadBytes` | no | no | `200000000` | Largest video downloaded. Lowered to the host ceiling. |
| `ImageTimeoutSeconds` | no | no | `120` | Deadline of one image call, retries and waits included. Lowered to the host ceiling `MaxTimeoutSeconds`. |
| `TimeoutSeconds` | no | no | `600` | Deadline of one video call (create, status, cancel or the download), retries and waits included. Lowered to the host ceiling. |
| `PollIntervalSeconds` | no | no | `5` | Seconds between status checks while `GenerateAsync` waits for a background render. |
| `MaxPollAttempts` | no | no | `120` | Status checks before `GenerateAsync` stops waiting. |
| `MaxRetries` | no | no | `2` | Retries after a `429` or a `5xx` answer. Lowered to the host ceiling `MaxRetries`. |
| `RetryBaseDelaySeconds` | no | no | `2` | Base of the exponential delay when the service sends no `Retry-After` (at most 30). |

A parameter that is not valid (for example a model id with a slash, an unknown `ImageApi`, a `BaseUrl` off the host list) makes the factory throw a `LariException` (invalid request, naming the parameter, never echoing a secret) when the client is built, so a bad value never reaches a request. A `BaseUrl` off the host list throws `ArgumentException`.

## Host policy

Rules only the host operator sets, under `Lari:Providers:GoogleGemini`. A tenant can lower a limit or narrow a list but never raise or widen. The provider never generates above these ceilings.

| Key | Default | Meaning |
| --- | --- | --- |
| `AllowedBaseHosts` | `generativelanguage.googleapis.com` | Hosts `BaseUrl` may use (comma-separated or indexed children). |
| `AllowedDownloadHosts` | `generativelanguage.googleapis.com` | Hosts a video may be downloaded from. |
| `MaxImageSize` | `2K` | Largest image size. `4K` needs an explicit change. |
| `MaxVideoResolution` | `720p` | Highest video resolution. `1080p` and `4K` need an explicit change. |
| `MaxVideoDurationSeconds` | `10` | Longest video. 15 seconds needs an explicit change; the value is capped at 15. |
| `MaxImageCount` | `4` | Largest `Count` of one image request (each image is one billed call). |
| `MaxResponseBytes` | 64 MB | Largest answer body read. |
| `MaxRequestBytes` | 20 MB | Largest request body, reference images included. |
| `MaxInlineVideoBytes` | 4 MB | Largest video accepted as inline base64 instead of a downloaded file. |
| `MaxDownloadBytes` | 200 MB | Ceiling of the tenant `MaxDownloadBytes`. |
| `MaxTimeoutSeconds` | `900` | Ceiling of the tenant timeouts. |
| `MaxRetries` | `4` | Ceiling of the tenant `MaxRetries`. |
| `MaxRetryAfterSeconds` | `60` | Longest `Retry-After` the client waits for. A longer one is not slept: the call fails with `quota_rejected` and the error carries the delay. |
| `AllowStoreInteractions` | `false` | Lets a tenant keep interactions at the service. |
| `AllowPrivateDestinations` | `false` | Turns the connect-time destination guard off for a private egress proxy. |

The defaults are conservative: image 1K (a portrait can be 2K), video 720p and 8 to 10 seconds; 1080p, 4K and 15 seconds are an explicit operator choice.

## Speech

`GeminiSpeechClient.SynthesizeAsync(SpeechSynthesisRequest)` (port `ISpeechSynthesisClient`, resolved like every other speech client through `ISpeechSynthesisClientProvider`; registering the factory is what makes `google-gemini-media` offer speech).

- **Surface.** The Interactions API, `POST /v1beta/interactions`, as the official speech page documents it (https://aistudio.google.com/docs/speech-generation, read 2026-12-02). That page documents no `generateContent` speech request, so none is implemented. The request is `model`, `input[]` of a `user_input` turn with one `text` item, `response_format` `{type: audio, mime_type: audio/l16, sample_rate: 24000}`, `generation_config.speech_config` `[{voice}]` and `store`. The pinned `Api-Revision` header of the image calls is not sent. The answer is read from `steps[]` (the `model_output` step, the last `audio` entry, base64 `data`).
- **Audio.** The service returns 16-bit mono PCM at 24 kHz; the client returns it as `audio/wav` in `SpeechSynthesisResult.Content` (`StorageKey` empty), or as raw PCM (`audio/L16;rate=24000`) when `OutputFormat` is `pcm`. `OutputFormat` accepts `wav` (default) and `pcm`. `DurationSeconds` is computed from the samples (rounded up).
- **Voice.** `VoiceProfileId` is the voice name (one of the 30 prebuilt voices, for example `Kore`, `Puck`, `Charon`) or a `voice_...` id; empty uses the module `DefaultVoiceId`. Listing voices (`GET /v1beta/voices`) is not exposed because the speech abstraction has no voice-listing port.
- **Style.** The request setting `style` (at most 1000 characters, for example "calm and warm") is sent as the documented `speech_metadata.style` of the text item. The page says the text is read verbatim, so stage directions belong in `style`, not in the text; inline tags such as `<short pause>` go in the text and should stay in English.
- **Language.** The service detects the language of the text (pt-BR works with no setting); `LanguageCode` is accepted and not sent, because the page documents no language field. The page advises against a permanent accent in `style`; use a library voice or voice design for that.
- **Limits.** Text up to 8000 characters; the response is capped by the host `MaxResponseBytes` and the request by `MaxRequestBytes`; one deadline (`SpeechTimeoutSeconds`) covers retries. A `429` or `5xx` is retried like every other call; a timeout after the request left is an unknown outcome and is never replayed. Failures are `GeminiException` with the same codes as the image client (`safety_blocked`, `unauthorized`, `quota_rejected`, `no_output`, `response_too_large`, and so on), and the message names the model and never the key.
- **Usage.** `SpeechSynthesisResult.Usage` carries the token counts of the answer when it has them; the price of the speech models is not in the bundled price catalog yet, so no cost is derived.
- **Not live-tested.** Every shape above comes from the documentation and is covered by fake-handler tests; it has not been run against the live service.

## Images

`GeminiImageClient.GenerateAsync(ImageGenerationRequest)`:

- **References.** `References` become inline image parts after the prompt, the reference with `Role` `anchor` first and the others in the caller's order. A reference that is not materialized (no `Content`) fails with `ArgumentException` naming its storage key; a reference is never dropped or ignored. At most 14 references (3 for `gemini-2.5-flash-image`); content types `image/png`, `image/jpeg` and `image/webp`.
- **Aspect ratio.** Empty leaves the model default. Accepted: `1:1`, `2:3`, `3:2`, `3:4`, `4:3`, `4:5`, `5:4`, `9:16`, `16:9`, `21:9` and the extreme `1:4`, `4:1`, `1:8`, `8:1` (the service decides which model offers the extremes). Any other value throws before a request.
- **Model per request.** `ImageGenerationRequest.ModelId` runs one request with another image model (for example `gemini-3-pro-image`) without changing the module `ImageModel`. The id must be a model id (letters, digits, dot, underscore, hyphen) or the request is refused before a call. The size rules and the host ceilings follow the model of the request, and so does the API surface only when `ImageApi` is empty (`generate-content` for `gemini-3.1-flash-lite-image`, `interactions` for every other model); an explicit `ImageApi` is kept for every model and is never switched silently, and the result reports it in `ModelId`. Whether the caller may pick a model is the caller's policy; the module does not keep an allow-list. A blank value keeps the module model.
- **Image API matrix.** Google documents Nano Banana Pro (`gemini-3-pro-image`), `gemini-nano-banana-2.1` and `gemini-3.1-flash-image` on the Interactions API (read 2026-12-01); `gemini-3.1-flash-lite-image` returns no image through Interactions in real tests and needs `generateContent`. Google's model page does not state which surface the Pro model accepts, so that is not assumed:

  | `ImageApi` | Request model | Surface used |
  | --- | --- | --- |
  | empty | `gemini-3.1-flash-lite-image` | `generate-content` |
  | empty | any other | `interactions` |
  | `interactions` or `generate-content` | any (module or per request) | the one set, always |

  When a call fails, the error message names the model and the API (`Gemini image call failed (model ..., api ...): Gemini request failed (400 invalid_request): <Google's reason>`) and the module logs a warning with the status, the code and the bounded, key-free body. Thinking level `minimal` is sent for every model; if Google rejects it for a model, set `ThinkingLevel` to `default`, `low` or `high`.
- **Quality and size.** `Quality` empty uses `ImageSize`. `1K`, `2K` and `4K` are explicit; `low` is `1K`, `standard` is the module default, `hd` is `2K`. A size above the host ceiling, or one the model does not offer (`gemini-3.1-flash-lite-image` and `gemini-2.5-flash-image` offer only `1K`), throws before a request.
- **Count.** Each image is one billed call and one call is made after the other. A failure of a later call fails the whole request and the message says how many images were already billed. `Count` above `MaxImageCount` throws.
- **Output format.** Only PNG (or empty) is accepted; the module does not convert. The `ContentType` of each image comes from the file signature (PNG, JPEG or WebP); anything else is `invalid_response`.
- **Thought images.** An intermediate image the model draws while reasoning (`thought`) is never returned.
- **Usage.** `GeneratedImage.Usage` carries `InputTokens`, `OutputTokens`, `TotalTokens` and `ThinkingTokens` of that image's call when the answer has them; a missing figure is null, not zero. `ProviderRequestId` is the interaction (or response) id.
- **Thought signatures.** Each call is a single turn, so the module does not echo signatures back and does not expose them.

`GeminiImageClient.EditAsync(ImageEditRequest)` sends the prompt and the image. The service has no mask: an `ImageEditRequest` with a `Mask` is refused with `ArgumentException`, never ignored.

## Video

`GeminiVideoClient` renders text to video, image to video (`VideoImageGenerationRequest.Image` is the first frame; `ImageUri` is not needed and is not used) and subject references (`VideoGenerationRequest.References`, anchor first, at most 6).

Checked before any request, each with `ArgumentException`: the prompt (not blank, at most 8000 characters), the duration (3 to 15 seconds and at most `MaxDurationSeconds`), the aspect ratio (`9:16` or `16:9`; empty leaves the model default), the references, and `OutputStorageUri` (the module returns bytes and cannot write to a storage URI). The resolution of the module must not exceed the host ceiling.

### Two modes

| `StoreInteractions` | `GenerateAsync` / `GenerateFromImageAsync` | `SubmitAsync` |
| --- | --- | --- |
| off (default) | One synchronous call under `TimeoutSeconds`. A timeout or a transport failure after the request left is `outcome_unknown` **without a handle**: the render cannot be found again, the API documents no idempotency key and the call may have been billed, so it is never replayed. | `NotSupportedException` (a background render needs a stored interaction). Nothing is sent. |
| on (host and tenant) | Submits in the background and polls until the render is done. | Returns a `GenerationJobHandle` (`ProviderRequestId` is the interaction name). |

With stored interactions, persist the whole handle and pass it back to any client instance, also after a restart, to check (`GetStatusAsync`, one GET), fetch (`GetResultAsync`, one GET plus the download) or cancel (`CancelAsync`) the render without paying for another. The handle holds the duration and resolution only, never a key or a URL. The idempotency key of `SubmitAsync` is ignored. A handle is refused before any request when it is not a Gemini handle or its id is not a plain id (letters, digits, dot, underscore, hyphen; an `interactions/` prefix is accepted). When polling stops after `MaxPollAttempts`, the exception has `IsOutcomeUnknown` and the `Handle`.

`CancelAsync` (not part of the Core contract) answers `Cancelled`, `AlreadyCompleted` (400 or 409) or `NotFound` (404).

| State of the interaction | `GenerationJobState` |
| --- | --- |
| `completed` (or an answer with a video and no status) | `Completed` |
| `failed`, `cancelled`, `incomplete`, `expired` | `Failed`, with `FailureCode` `generation_failed` and a bounded message |
| a safety reason in the answer | `Failed`, with `FailureCode` `safety_blocked` |
| any other | `InProgress` |

### Download and audio

The video comes back as a file location or as inline base64. A location is downloaded through the shared `SafeMediaDownloader` (https only, an allowlisted host, no IP literal, at most one checked redirect, a size cap, an MP4 signature check) with the destination guard. The API key is added only to requests for the API host itself, never to another allowlisted host or after a redirect. Inline base64 is accepted only up to `MaxInlineVideoBytes` and must be an MP4. The provider URL is never returned or kept: `GeneratedVideo.SourceUri` is null and the bytes are the result, so copy them to your storage promptly (a file of the Files API expires after 48 hours).

**Audio.** Gemini Omni produces native, synchronized audio and the API has no switch to turn it off, so `GenerateAudio` is not a promise of silence and the prompt is never rewritten to ask for it. The result tells the truth about the file: `GeneratedVideo.HasAudioTrack` is `true` or `false` as read from the MP4 header, or `null` when the header could not be read. A host that must not publish the model's audio (for example a piece with an approved voice) removes the track downstream when the flag is `true` or `null`. Native speech is not evaluated by the source outside English.

`GeneratedVideo.DurationSeconds` is the duration stated by the file when it states one, otherwise the requested one; `Usage.DurationSeconds` is the same figure, plus the token figures the answer carries.

## Errors

Failures are `GeminiException` (an `HttpRequestException`) with a `Category`, a stable `Code`, the `StatusCode`, the `RetryAfter` the service sent, `IsRetryable`, `IsOutcomeUnknown` and, when a render was already submitted, the `Handle`. Match on `Code`, never on the message.

| Code | Cause | Retried by the module | `IsRetryable` |
| --- | --- | --- | --- |
| `safety_blocked` | Prompt, reference or output refused for safety or policy (a block reason, a safety finish reason, a failed status, or a 400 that says so) | never | no |
| `quota_rejected` | 429 | up to `MaxRetries` times when the wait fits `MaxRetryAfterSeconds` and the deadline | yes, later |
| `unavailable` | 5xx, or a failure before a connection existed | up to `MaxRetries` times | yes |
| `invalid_request` | 400, 413, 422 | no | no |
| `unauthorized` | 401, 403, or a 400 about the API key | no | no |
| `not_found` | 404 (model or interaction) | no | no |
| `outcome_unknown` | Timeout, or a transport failure after the connection existed | never | no |
| `invalid_response` | Malformed JSON (also `IsOutcomeUnknown`), a file that is not what it claims, a bad id | no | no |
| `response_too_large` | An answer, inline video or download above its cap | no | no |
| `redirect_refused` | A redirect answer | no | no |
| `no_output` | A successful answer without an image or video (for example text only) | no | no |
| `generation_failed` | A render that ended without a result and without a safety reason | no | no |

A safety refusal is never worked around: the module does not edit the prompt or the references to get past it, and it never switches provider. A quota rejection does not switch provider either; the caller decides. All messages are bounded (500 characters of the service text) and have the key redacted. A cancellation by the caller is not wrapped.

## Wire assumptions

The wire contract follows the public description of the APIs. Every reading of an answer is defensive (snake_case and camelCase spellings, unknown fields ignored, a missing field reads as absent) and each assumption lives in one place (`Wire/`), covered by fixtures. The following points rest on that description alone:

- **Which surface and revision.** The default `ImageApi` is `interactions` (`generate-content` for `gemini-3.1-flash-lite-image`, found in real tests) with `ApiRevision` `2026-05-20`; `generate-content` is the alternative. The exact Interactions field names (`input` parts, `response_modalities`, `generation_config.image_config`, `generation_config.video_config`, `thinking_level`, `background`, `store`, the `role` of an input image) are assumptions.
- **Background renders and cancel.** Whether the service lets a render run in the background and be read by name, the id format, the status values and the cancel route (`POST .../interactions/{id}/cancel`) follow the documentation. `store=false` is documented as incompatible with background mode, which is why background needs `StoreInteractions`.
- **Delivery and download.** That `delivery: "uri"` is the right switch, what the file location looks like, whether the download needs the key (the module adds it for the API host only) and whether the location points at the media or at file metadata (a non-MP4 answer is refused as `invalid_response`).
- **Safety signals.** The module treats any block reason, finish reason, error status or error message that mentions safety, a prohibited content type, a block list, a sensitive-information filter or recitation as `safety_blocked`. The real values per surface follow the provider documentation.
- **Thinking level.** Whether `minimal` is accepted by every image model, and its effect on identity consistency.
- **Usage.** Whether answers carry token counts for images and video, and how they compare with the invoice. A missing figure stays null.
- **Quota behaviour.** The `Retry-After` the service sends on a quota answer, and whether a daily quota answer carries one.
- **Audio.** Whether any way exists to ask for a silent render. The module reports the track as found.
- **Image extremes.** Which models accept the extreme aspect ratios and which size names (`0.5K`, `512`) exist; only `1K`, `2K` and `4K` are sent.

## Live contract tests

`GeminiLiveContractTests` call the real API and are skipped unless `LARI_TEST_LIVE_GEMINI=1` and `LARI_TEST_LIVE_GEMINI_API_KEY` are set (see "Live contract tests" in the [providers index](index.md)). The image scenario costs about 0.04 USD and fits the default cap of 0.05 USD; the video scenario (3 seconds at 360p) costs about 0.07 USD and is skipped until `LARI_TEST_LIVE_GEMINI_MAX_COST_USD` is raised on purpose. `LARI_TEST_LIVE_GEMINI_IMAGE_API=generate-content` runs the image scenario against that surface. Use a key with a spending limit.
