← [Providers](index.md) · [Documentation home](../README.md)

# Provider configuration reference

This page lists the module parameters, defaults and host-level fallback keys of the model providers that are described only in the [provider overview](index.md): OpenRouter, Z.AI, Anthropic, Vertex AI (chat and Imagen/Veo), AWS Bedrock, Pollinations, OpenAI image and speech, and Runway. The media providers with their own guides (ElevenLabs, fal, Gemini, HeyGen, ComfyUI, MuseTalk, VoiceStudio) keep their parameter tables in those guides.

Every value is a module parameter in the `Modules:{module id}:{Parameter}` path. Host values pin a parameter above a tenant's stored value (see [Modules](../modules/index.md)). Parameters marked secret are masked in the module administration API. A blank "Default" means the descriptor declares none. Defaults below come from the module descriptors and option classes in each package.

The chat model parameter (`Model`, `ModelId` on Bedrock and Vertex AI) is the provider's default model, shown as "Default model" in the module's Configure dialog: an agent's own model overrides it, and it serves calls that run without one. See [which model is used](../modules/index.md#which-model-is-used-agent-module-default-host-default).

Several providers read a second, legacy host key for a few parameters when the `Modules:` key is unset. Those legacy keys are read through `IConfiguration`, so they work as environment variables or as top-level configuration keys.

A provider that is enabled for the tenant but has no value for a required parameter (secret or not, and no default) fails to build its client with `The provider <name> is enabled but not configured: set <parameter names> in Admin > Modules` (the check runs only when the factory fails, so a provider that has another source for the value is not refused). The names are the missing parameters, never their values. A run ends with `RunFailed` and the code `provider_not_configured` in the event data, the API answers `409` with the same code in the problem document, and a RAG document ends `Failed` with the same text (and is not retried). The log line is a single Warning (`RunId`, `TenantHash`, `Agent`, `Provider`, `ErrorCode`, `MissingParameters`).

## OpenRouter (`openrouter`)

Registration: `AddOpenRouter()` ([details](index.md#openrouter-lariaiprovidersopenrouter)).

| Parameter | Required | Secret | Default | Legacy host key | Effect |
| --- | --- | --- | --- | --- | --- |
| `ApiKey` | yes | yes | none | `OPENROUTER_API_KEY` | API key. |
| `Model` | yes | no | `google/gemini-3.5-flash-lite` | `OPENROUTER_MODEL` | Chat model id. Pre-filled with a cheap paid model that supports tools and streaming and worked reliably in real runs; see the [quick start table](index.md#quick-start-with-the-pre-filled-defaults). `openrouter/free` is a rate-limited free alternative. |
| `EmbedModel` | no | no | `openai/text-embedding-3-small` | `OPENROUTER_EMBED_MODEL` | Embedding model id. |
| `BaseUrl` | no | no | `https://openrouter.ai/api/v1` | none | API base URL, https only, on a host of the operator list `Lari:Providers:OpenRouter:AllowedBaseHosts` (default `openrouter.ai`). |
| `TimeoutSeconds` | no | no | `600` | none | Request timeout. |
| `SiteName` | no | no | none | none | Sent as `X-Title`. |
| `SiteUrl` | no | no | none | none | Sent as `HTTP-Referer`. |

## Z.AI (`zai`)

Registration: `AddZAI()` ([details](index.md#zai-lariaiproviderszai)).

| Parameter | Required | Secret | Default | Legacy host key | Effect |
| --- | --- | --- | --- | --- | --- |
| `ApiKey` | yes | yes | none | `ZAI_API_KEY` | API key. |
| `Model` | yes | no | `glm-4.7-flashx` | `ZAI_MODEL` | Chat model id. Pre-filled with the cheapest paid GLM text model (the free flash models have undocumented rate limits). |
| `EmbedModel` | no | no | none (uses `Model` when unset) | none | Embedding model id. |
| `BaseUrl` | no | no | `https://api.z.ai/api/paas/v4` | none | API base URL, https only, on a host of the operator list `Lari:Providers:ZAI:AllowedBaseHosts` (default `api.z.ai`). |

## Anthropic (`anthropic`)

Registration: `AddGoogleGeminiChat()` (module `google-gemini`; Gemini API chat and embeddings with an API key, see the [Gemini guide](gemini.md#chat-and-embeddings-module-google-gemini)). Parameters: `ApiKey` (secret, required), `ModelId` (default `gemini-3.5-flash-lite`), `EmbedModel` (`gemini-embedding-001`), `EmbedDimensions` (model default 3072), `BaseUrl`, `ChatTimeoutSeconds` (300), `StreamIdleTimeoutSeconds` (120), `MaxRetries` (2), `RetryBaseDelaySeconds` (2), `ModelCatalogCacheMinutes` (10). `BaseUrl` must be https on a host of the operator list `Lari:Providers:GoogleGemini:AllowedBaseHosts` (default `generativelanguage.googleapis.com`).

Registration: `AddAnthropic()`. The parameter table is in the [Anthropic section](index.md#anthropic-lariaiprovidersanthropic) (`ApiKey`, `Model`, `BaseUrl`, `ApiVersion`, `WorkspaceId`, `PromptCaching`, `ThinkingBudgetTokens`). `BaseUrl` must be https on a host of the operator list `Lari:Providers:Anthropic:AllowedBaseHosts` (default `api.anthropic.com`); see [Operator endpoint policy](#operator-endpoint-policy). A missing or blank `ApiKey` or `Model` makes the factory throw a `LariException` (invalid request) that names the parameter; the tenant-aware provider turns it into the "enabled but not configured" error. The extension declares no legacy host keys.

## Google Vertex AI (`google`)

Registration: `AddVertexAIChatClient()` ([details](index.md#google-vertex-ai-lariaiprovidersgoogle)). Authentication is Application Default Credentials, not a module parameter.

| Parameter | Required | Default | Legacy host key | Effect |
| --- | --- | --- | --- | --- |
| `ProjectId` | yes | none | `GOOGLE_PROJECT_ID` | GCP project. |
| `Location` | no | `us-central1` | `GOOGLE_LOCATION` | Vertex region. |
| `ModelId` | no | `gemini-3.5-flash-lite` | `GOOGLE_MODEL_ID` | Chat model id. (`gemini-1.5-pro`, the former default, is retired.) |
| `EmbedModel` | no | `text-embedding-005` | none | Embedding model id. `text-embedding-004`, the former default, is no longer offered; Google retires both on 2027-04-01. |
| `ApiEndpoint` | no | none | none | Endpoint override (`host`, `host:port` or https URL); otherwise `{Location}-aiplatform.googleapis.com`. When it is set it also gives the provider URI in the client metadata, ahead of `Location`. Must be on the operator list `Lari:Providers:GoogleVertex:AllowedApiEndpoints` (default `googleapis.com`). |
| `ModelPublisher` | no | `google` | none | Publisher segment of the model path. |
| `ModelPath` | no | none | none | Full model resource path override. |
| `CachedContent` | no | none | none | Cached-content resource name. |
| `SafetySettings` | no | none | none | Semicolon-separated `Category=Threshold` pairs. |

None of these is secret. Model availability in a project or region is provider-side and not checked here.

## Google Imagen and Veo (`google-media`)

Registration: `AddGoogleMediaGeneration()` ([details](index.md#google-media-models-lariaiprovidersgoogle-module-google-media)).

| Parameter | Required | Default | Effect |
| --- | --- | --- | --- |
| `ProjectId` | yes | none (host fallback `GOOGLE_PROJECT_ID`) | GCP project. |
| `Location` | no | `us-central1` | Vertex region. |
| `ImagenModel` | no | none | Text-to-image model; a call fails with `google_media_model_not_configured` until set. |
| `ImagenEditModel` | no | none | Edit and reference-image model; same failure code. |
| `VideoModel` | no | none | Veo model; same failure code. |
| `VideoResolution` | no | `720p` | Veo output resolution: `720p`, `1080p` or `4k` (case-insensitive; another value keeps the default). A higher resolution costs more and needs a model that supports it. |
| `BaseUrl` | no | `https://aiplatform.googleapis.com` | REST base URL, https only, on a host of the operator list `Lari:Providers:GoogleMedia:AllowedBaseHosts` (default `googleapis.com`). |
| `TimeoutSeconds` | no | `900` | Provider timeout. |
| `PollIntervalSeconds` | no | `5` | Veo poll interval, at most 60. |
| `MaxPollAttempts` | no | `180` | Veo polling attempts, at most 720. |
| `MaxDownloadBytes` | no | `536870912` (512 MiB) | Largest Veo output downloaded from Cloud Storage, at most 2 GiB. |

## AWS Bedrock (`amazon`)

Registration: `AddBedrockChatClient()` ([details](index.md#aws-bedrock-lariaiprovidersamazon)).

| Parameter | Required | Secret | Default | Legacy host key | Effect |
| --- | --- | --- | --- | --- | --- |
| `Region` | no | no | `us-east-1` | `AWS_REGION` | AWS region. |
| `ModelId` | no | no | `global.amazon.nova-2-lite-v1:0` | `AWS_MODEL_ID` | Chat model id. The default is the global cross-region inference profile of Amazon Nova 2 Lite, so the credentials need the inference-profile permissions (see [Default models](index.md#aws-bedrock-lariaiprovidersamazon)). |
| `EmbedModel` | no | no | `amazon.titan-embed-text-v2:0` | none | Embedding model id. Titan Text Embeddings V2 returns 1024-dimensional vectors by default (V1 returned 1536). |
| `AccessKey` | no | yes | none | `AWS_ACCESS_KEY` | Explicit access key id; must be paired with `SecretKey`. |
| `SecretKey` | no | yes | none | `AWS_SECRET_KEY` | Explicit secret key. |
| `SessionToken` | no | yes | none | `AWS_SESSION_TOKEN` | Session token for temporary STS credentials; requires `AccessKey` and `SecretKey` (chat and embeddings). |
| `ProfileName` | no | no | none | none | Shared AWS profile (chat client only). Host configuration only (`Modules:amazon:ProfileName`): a tenant cannot set it and a value stored for a tenant is ignored. |
| `MaxRetries` | no | no | none | none | AWS SDK retry attempts. |
| `Timeout` | no | no | none | none | Per-request timeout as a `TimeSpan` string. |
| `EndpointOverride` | no | no | none | none | Replaces the SDK-computed endpoint; an https URL on a host of the operator list `Lari:Providers:Bedrock:AllowedEndpointHosts` (default `amazonaws.com`, `amazonaws.com.cn`). |
| `GuardrailId`, `GuardrailVersion` | no | no | none | none | Bedrock guardrail and its version (`DRAFT` or a version number; the console checks the format). |
| `GuardrailTrace`, `GuardrailStreamProcessingMode` | no | no | none | none | `enabled`, `enabled_full` or `disabled` for the guardrail assessment in the response; `sync` or `async` scanning of a streamed response. |
| `ApiKey` | no | yes | none | `AWS_BEARER_TOKEN_BEDROCK` | Amazon Bedrock API key sent as an HTTP bearer token instead of a signed request; cannot be combined with `AccessKey`, `SecretKey` or `ProfileName`. |
| `PromptCaching` | no | no | `false` | none | Adds `cachePoint` checkpoints (system prompt, last tool, end of the conversation) for models that support them. |
| `CacheTtl` | no | no | `5m` | none | `5m` or `1h`; the one-hour value is sent only to Claude models that list it, others fall back to `5m`. |
| `CacheTools`, `CacheConversation` | no | no | `true` | none | Which checkpoints are placed besides the system prompt (at most three of the four a model allows). |
| `ReasoningStyle` | no | no | `Auto` | none | `Auto` reads the style from the model id; `Adaptive` or `Budget` force one for an application inference profile ARN; `None` never sends a reasoning field. |
| `DefaultEffort` | no | no | none | none | `low` to `max`, sent when the agent sets no reasoning and the model lists the level. |
| `InterleavedThinking`, `AnthropicBeta` | no | no | `false`, none | none | The interleaved-thinking beta value for budget-style Claude models, and extra comma-separated `anthropic_beta` values. |
| `ForcedToolChoicePolicy` | no | no | `Fail` | none | `Fail` or `Auto` when a required tool call meets thinking, which Claude rejects. |
| `ServiceTier`, `Latency` | no | no | none | none | Converse `serviceTier` (`default`, `flex`, `priority`, `reserved`) and `performanceConfig.latency` (`standard`, `optimized`). `ServiceTier` is agent-overridable (the cost is the price of the tier the response reports; a tier without a catalog price is recorded as unpriced). `Latency` is operator-only (its own price is not recorded). |
| `RetryMode` | no | no | `Standard` | none | AWS SDK retry strategy, `Standard` or `Adaptive`; the attempts are `MaxRetries`. |
| `IncludeInferenceProfiles` | no | no | `true` | none | Lists the system-defined inference profiles (`us.`, `eu.`, `apac.`, `global.`) in the model list. |

## Pollinations (`pollinations`)

Registration: `AddPollinations()` or `AddPollinations(Action<PollinationsOptions>)` ([details](index.md#pollinations-lariaiproviderspollinations)). Each host key is read from `Modules:pollinations:{Parameter}`, then `Lari:Providers:Pollinations:{Parameter}`, then the legacy key where one exists.

| Parameter | Secret | Default | Legacy host key |
| --- | --- | --- | --- |
| `ApiKey` | yes (optional) | none | `POLLINATIONS_API_KEY` |
| `BaseUrl` | no | `https://gen.pollinations.ai` | none (https only, on a host of the operator list `Lari:Providers:Pollinations:AllowedBaseHosts`) |
| `Model` | no | `openai/gpt-oss-20b` | `POLLINATIONS_MODEL` |
| `EmbedModel` | no | `openai-3-small` | `POLLINATIONS_EMBED_MODEL` |
| `ImageModel` | no | `zimage` | `POLLINATIONS_IMAGE_MODEL` |
| `VideoModel` | no | `veo` | `POLLINATIONS_VIDEO_MODEL` |
| `SpeechModel` | no | `openai/tts-1` | `POLLINATIONS_SPEECH_MODEL` |
| `TextTimeoutSeconds` | no | `300` | none |
| `ImageTimeoutSeconds` | no | `600` | none |
| `VideoTimeoutSeconds` | no | `1200` | none |
| `AudioTimeoutSeconds` | no | `300` | none |
| `MaxRetries` | no | `3` | none |
| `RetryBaseDelaySeconds` | no | `2` | none |

The host options `MaxDownloadBytes` (100,000,000) caps an image, video or speech result and `MaxChatResponseBytes` (16,000,000) a non-streaming chat answer; a larger body is refused while it is read. They are set in code, through `AddPollinations(options => ...)`, not from configuration.

## OpenAI image generation (`openai-media`)

Registration: `AddOpenAIMediaGeneration()` ([details](index.md#openai-image-generation-openai-media)).

| Parameter | Required | Secret | Default | Effect |
| --- | --- | --- | --- | --- |
| `ApiKey` | yes | yes | none | API key. A tenant client uses the resolved module value, else the host fallback `Modules:openai-media:ApiKey`, then `OPENAI_API_KEY`. |
| `BaseUrl` | no | no | `https://api.openai.com/v1` | API base URL, https only, on a host of the operator list. |
| `AllowedBaseHosts` | no | no | `api.openai.com` | Hosts the base URL may use; can only narrow the operator list `Lari:Providers:OpenAIImage:AllowedBaseHosts`. |
| `ImageModel` | no | no | `gpt-image-2.6-flare` | Image model. |
| `TimeoutSeconds` | no | no | `180` | Deadline of one call, in seconds, applied by the client; capped by the host ceiling `Lari:Providers:OpenAIImage:MaxTimeoutSeconds` (default `600`). |

## OpenAI-compatible speech (`openai-speech`)

Registration: `AddOpenAISpeech()`. The parameter table, limits and host policy keys under `Lari:Providers:OpenAISpeech` are in the [overview](index.md#openai-compatible-speech-lariaiprovidersopenai).

## OpenAI-compatible transcription (`openai-transcription`)

Registration: `AddOpenAITranscription()`. The parameter table, limits and host policy keys under `Lari:Providers:OpenAITranscription` are in the [overview](index.md#openai-compatible-transcription-lariaiprovidersopenai).

## Runway (`runway-media`)

Registration: `AddRunwayMediaGeneration()` ([details](index.md#runway-lariaiprovidersrunway)).

| Parameter | Required | Secret | Default | Effect |
| --- | --- | --- | --- | --- |
| `ApiKey` | yes | yes | none (host fallback `RUNWAYML_API_SECRET`) | API key. |
| `BaseUrl` | no | no | `https://api.dev.runwayml.com` | API base URL, https only, on a host of the operator list `Lari:Providers:Runway:AllowedBaseHosts` (default `api.dev.runwayml.com`). |
| `Model` | no | no | `gen4.5` | Video model. |
| `ApiVersion` | no | no | `2024-11-06` | Runway API version header. A `YYYY-MM-DD` date; the console offers the default and accepts another date. |
| `TimeoutSeconds` | no | no | `900` | Bound of one call (creation and polling). |
| `DownloadTimeoutSeconds` | no | no | `300` | Bound of the download of the finished video; when it runs out the call throws `RunwayTimeoutException` with the handle of the task. |
| `PollIntervalSeconds` | no | no | `5` | Task poll interval. |
| `MaxPollAttempts` | no | no | `180` | Task polling attempts. |
| `DownloadHostAllowlist` | no | no | `runwayml.com,dnznrvs05pmza.cloudfront.net` | Download hosts; a tenant value can only narrow the host list `Lari:Providers:Runway:DownloadHostAllowlist`. |
| `MaxDownloadBytes` | no | no | `536870912` (512 MiB) | Largest generated video downloaded; a tenant value can only lower the host ceiling `Lari:Providers:Runway:MaxDownloadBytes`. |

`Lari:Providers:Runway:AllowPrivateDestinations` (default `false`) relaxes the connect-time destination guard for a private egress proxy. `Lari:Providers:Runway:MaxDownloadBytes` (default 512 MiB) is the host ceiling for the download size; an invalid or non-positive tenant value falls back to the ceiling.

## Default agent provider

The built-in `DefaultAgent` chooses its provider at run time unless the host pins it. These keys belong to the API host (environment form `DefaultAgent__...`).

| Key | Default | Meaning |
| --- | --- | --- |
| `DefaultAgent:ChatClientName` | empty | Empty keeps the agent automatic; a module name pins it (no resolution happens). |
| `DefaultAgent:ModelId` | empty | Model of a pinned agent; empty means the provider's default model. A model without a name points at OpenRouter. |
| `DefaultAgent:ProviderPreference` | `anthropic, google-gemini, openrouter, amazon, google, openai, zai, pollinations, local-echo` | Order of the modules the automatic agent tries (comma-separated, or an indexed list). Names that are not registered are skipped. |
| `Lari:Providers:LocalEcho:Enabled` | `false` | Registers the offline `local-echo` provider so the preference list can fall back to it. |

A module is usable for a tenant when it is registered as a model provider with a chat client factory, **enabled for the tenant**, and **fully configured**: every parameter marked required resolves to a non-empty value (host configuration `Modules:{module}:{Parameter}`, then the tenant's stored value, then the declared default). AWS Bedrock declares no required parameter but needs one credential set (`ApiKey`, `AccessKey` with `SecretKey`, or `ProfileName`); a role-based credential that the process picks up on its own is not detected, so pin `DefaultAgent:ChatClientName=amazon` in that case. A module with no required parameter and an optional key (Pollinations) counts as configured once enabled. The model is the module's own `Model` or `ModelId` value (OpenRouter without a declared model uses `openai/gpt-oss-20b`); an agent explicitly bound to a provider and model is never affected. The chosen provider and model are stored on the run and shown in its trace; a run with no usable provider fails with `provider_not_configured`.

## Tests

These providers are covered by unit and fake-HTTP tests in their `Lari.AI.Providers.*.Tests` projects. Most also have an opt-in live suite that calls the real service with your own credentials; see [Live provider tests](../operations/live-provider-tests.md).

## Operator endpoint policy

The host operator owns the list of hosts a provider may send its credential to. The keys are read from host configuration (never from a tenant), accept a comma-separated value or indexed children, and an entry matches the host itself and its subdomains (an IP literal, `localhost` or a `*.localhost` name only by exact entry). A tenant `AllowedBaseHosts` parameter, where a module declares one, can only narrow the list. The base URL must be https without user info, query or fragment. The shared implementation is `ProviderEndpointPolicy` in `Lari.AI.Core.Providers.Domain`; the named HTTP client of each listed provider never follows a redirect. A host that must use a gateway adds its host here.

| Module | Operator key | Default |
| --- | --- | --- |
| `elevenlabs-media` | `Lari:Providers:ElevenLabs:AllowedBaseHosts` | `elevenlabs.io` |
| `openai-speech` | `Lari:Providers:OpenAISpeech:AllowedBaseHosts` | `api.openai.com` |
| `openai-media` | `Lari:Providers:OpenAIImage:AllowedBaseHosts` | `api.openai.com` |
| `openrouter` | `Lari:Providers:OpenRouter:AllowedBaseHosts` | `openrouter.ai` |
| `zai` | `Lari:Providers:ZAI:AllowedBaseHosts` | `api.z.ai` |
| `runway-media` | `Lari:Providers:Runway:AllowedBaseHosts` | `api.dev.runwayml.com` |
| `fal-media` | `Lari:Providers:Fal:AllowedBaseHosts` | `fal.run` |
| `pollinations` | `Lari:Providers:Pollinations:AllowedBaseHosts`; `Lari:Providers:Pollinations:DownloadHostAllowlist` (hosts an image result URL may be fetched from, besides the endpoint host) | `gen.pollinations.ai`; `pollinations.ai` |
| `google-media` | `Lari:Providers:GoogleMedia:AllowedBaseHosts` | `googleapis.com` |
| `google-gemini`, `google-gemini-media` | `Lari:Providers:GoogleGemini:AllowedBaseHosts` (one policy for both modules) | `generativelanguage.googleapis.com` |
| `google` (Vertex AI `ApiEndpoint`) | `Lari:Providers:GoogleVertex:AllowedApiEndpoints` | `googleapis.com` |
| `anthropic` | `Lari:Providers:Anthropic:AllowedBaseHosts` (plus `Lari:Providers:Anthropic:AllowInsecureLoopback`, default `false`) | `api.anthropic.com` |
| `whatsapp` (channel, `GraphApiBaseUrl`; the client does not disable redirects) | `Lari:Providers:WhatsApp:AllowedBaseHosts` (plus `Lari:Providers:WhatsApp:AllowInsecureLoopback`, default `false`) | `graph.facebook.com` |
| `voicestudio-media` | `Lari:Providers:VoiceStudio:AllowedBaseHosts` (plus `Lari:Providers:VoiceStudio:AllowInsecureLoopback` and `Lari:Providers:VoiceStudio:AllowInsecurePrivateNetwork`, both default `false`) | none (empty: every address is rejected until the operator lists a host) |
| `amazon` (Bedrock `EndpointOverride`) | `Lari:Providers:Bedrock:AllowedEndpointHosts` | `amazonaws.com`, `amazonaws.com.cn` |

`ApiEndpoint` and `EndpointOverride` are normalized before the check: a scheme, port and path are ignored, a scheme other than https and user info are refused, and the endpoint a Vertex client derives from `Location` is checked too. The check runs before an ADC token or an AWS credential is resolved. A rejection throws `ArgumentException` naming the module and the host, never a credential. The providers not in the table have other rules, described in their guides: ComfyUI (`AllowedBaseUrls`), MuseTalk (a host-only `BaseUrl`), fal and HeyGen (download host allowlists; fal also has the `AllowedBaseHosts` row above).

## Related documentation

- [Provider overview](index.md), [package inventory](../packages/index.md) and [Modules](../modules/index.md)
- [Token pricing sources](token-pricing.md)
