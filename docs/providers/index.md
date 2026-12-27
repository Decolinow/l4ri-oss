← [Documentation home](../README.md)

# AI Providers

Lari.AI is designed to work with any provider that implements `Microsoft.Extensions.AI` interfaces. The repository ships chat adapters for OpenRouter, Z.AI, Anthropic, Google Vertex AI, AWS Bedrock, Pollinations and the Gemini API (API key), embedding adapters for every one of them except Anthropic; media adapters for OpenAI, Google Vertex and Gemini, Pollinations, Runway, ElevenLabs, VoiceStudio, fal, HeyGen, MuseTalk and ComfyUI. MuseTalk and VoiceStudio are .NET clients for operator-hosted local services; neither package ships its model runtime or service. `Lari.AI.Providers.TypeSafe` adapts TypeSafe's Jev decision model for the [guardrails](../security/guardrails.md#jev-typesafe).

## Registration summary

| Package | Registration | Module id | Capabilities |
| --- | --- | --- | --- |
| `Lari.AI.Providers.OpenRouter` | `AddOpenRouter(...)` (`AddOpenRouterDefaultEmbeddingGenerator` for a default embedding generator) | `openrouter` | Chat, embeddings, model listing, pricing |
| `Lari.AI.Providers.ZAI` | `AddZAI(...)` | `zai` | Chat, embeddings, model listing, pricing |
| `Lari.AI.Providers.Anthropic` | `AddAnthropic()` | `anthropic` | Chat (Messages API), pricing; also the connection type of Claude Code agents |
| `Lari.AI.Providers.Google` | `AddVertexAIChatClient(...)`; `AddGoogleMediaGeneration()` | `google`; `google-media` | Vertex chat and embeddings; Imagen and Veo |
| `Lari.AI.Providers.GoogleGemini` | `AddGoogleGeminiChat()`; `AddGoogleGeminiMedia()` (`AddGoogleGemini()` for both) | `google-gemini`; `google-gemini-media` | Gemini API with an API key: chat and embeddings; image, video and speech. See [Gemini](gemini.md) for the two Google paths (API key or Vertex AI) |
| `Lari.AI.Providers.Amazon` | `AddBedrockChatClient(...)` | `amazon` | Chat and embeddings |
| `Lari.AI.Providers.OpenAI` | `AddOpenAIMediaGeneration()`; `AddOpenAISpeech()` | `openai-media`; `openai-speech` | Image generation; text-to-speech. No chat or embedding client |
| `Lari.AI.Providers.Pollinations` | `AddPollinations(...)` | `pollinations` | Chat, embeddings, image, video, speech |
| `Lari.AI.Providers.Runway` | `AddRunwayMediaGeneration()` | `runway-media` | Video |
| `Lari.AI.Providers.ElevenLabs` | `AddElevenLabs()` | `elevenlabs-media` | Speech, voice design |
| `Lari.AI.Providers.Fal` | `AddFal()` | `fal-media` | Image to video |
| `Lari.AI.Providers.HeyGen` | `AddHeyGen()` | `heygen-media` | Talking-avatar video |
| `Lari.AI.Providers.MuseTalk` | `AddMuseTalk()` | `musetalk-media` | Local talking-avatar jobs through an operator-hosted FastAPI service |
| `Lari.AI.Providers.VoiceStudio` | `AddVoiceStudio()` | `voicestudio-media` | Local speech synthesis and voice-profile operations through an operator-hosted VoiceStudio service whose host the operator lists in `Lari:Providers:VoiceStudio:AllowedBaseHosts`; see the [VoiceStudio guide](voicestudio.md) |
| `Lari.AI.Providers.ComfyUi` | `AddComfyUi()` | `comfyui-media` | Local image generation |

Capabilities by package, as implemented (a dash means the package has no client for it):

| Package | Chat | Embeddings | Image | Speech | Video | Voice | Avatar |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Amazon (Bedrock) | yes | yes | - | - | - | - | - |
| Anthropic | yes | - | - | - | - | - | - |
| ComfyUi | - | - | yes (local, generation and img2img) | - | - | - | - |
| ElevenLabs | - | - | - | yes | - | design | - |
| Fal | - | - | - | - | image to video | - | - |
| Google (Vertex AI) | yes | yes | Imagen (generation, editing) | - | Veo | - | - |
| GoogleGemini | yes | yes | yes | - | yes | - | - |
| HeyGen | - | - | - | - | - | - | yes |
| MuseTalk | - | - | - | - | - | - | yes (local) |
| OpenAI | - | - | yes | yes | - | - | - |
| OpenRouter | yes | yes | - | - | - | - | - |
| Pollinations | yes | yes | yes | yes | yes | - | - |
| Runway | - | - | - | - | yes | - | - |
| VoiceStudio | - | - | - | yes (local) | - | cloning | - |
| ZAI | yes | yes | - | - | - | - | - |

Every module parameter, default and legacy host key of the chat, embedding, Vertex, Runway and OpenAI image providers is tabulated in the [configuration reference](configuration-reference.md); the media providers with their own guides list theirs there. Provider options use the `Modules:{module id}:{parameter}` configuration path, provider-specific host policy is under `Lari:Providers:{Name}` where implemented, and secrets are module parameters flagged `IsSecret`; see [Modules](../modules/index.md). Host values resolved by `ModuleParameterResolver` take precedence over a tenant's stored value and therefore pin that parameter. An endpoint stored by a tenant is otherwise tenant-selected; host policy is provider-specific, not a universal URL allowlist. The shared rule is the public static class `ProviderEndpointPolicy` (`Lari.AI.Core.Providers.Domain`): an absolute https URL without user info, query or fragment whose host is listed by the operator in `Lari:Providers:{Name}:AllowedBaseHosts` (comma-separated or indexed children; an entry matches the host itself and its subdomains; an IP literal, `localhost` or a `*.localhost` name matches only an exact entry). A tenant `AllowedBaseHosts` module parameter can only narrow that list. A rejected URL throws `ArgumentException` naming the provider and the host, never a key, and no request is made. `elevenlabs-media` (default host `elevenlabs.io`), `openai-speech` and `openai-media` (`api.openai.com`), `openrouter` (`openrouter.ai`), `zai` (`api.z.ai`), `runway-media` (`api.dev.runwayml.com`), `pollinations` (`gen.pollinations.ai`), `google-media` (`googleapis.com`) and `google-gemini-media` enforce it on the base URL. `google` (Vertex AI chat and embeddings, `ApiEndpoint`, default `googleapis.com`) and `amazon` (Bedrock, `EndpointOverride`, default `amazonaws.com` and `amazonaws.com.cn`) enforce it on the endpoint after normalizing it: a scheme, port and path are ignored for the match, a scheme other than https and user info are refused, and the endpoint derived from the Vertex `Location` is checked as well. The named HTTP clients of the HTTP providers never follow a redirect, and the check runs before an ADC token, an AWS credential or an API key is used. The keys are tabulated in the [configuration reference](configuration-reference.md#operator-endpoint-policy). Anthropic (`anthropic`, default host `api.anthropic.com`, key `Lari:Providers:Anthropic:AllowedBaseHosts`) enforces it too, in the factory before the client is built; `http` is refused unless the operator sets `Lari:Providers:Anthropic:AllowInsecureLoopback=true` and lists the loopback host by its exact name. Google uses ADC credentials, Google Media uses an ADC bearer token, and Pollinations can send its optional API key as a bearer token; each of those endpoints is now on an operator list. **Breaking:** a tenant that uses a private gateway, a non-default Vertex or Bedrock endpoint (private service connect, a VPC endpoint outside `amazonaws.com`) or another Runway, Pollinations or Anthropic host (a gateway, an `http` base URL) needs the operator to list that host.

## Quick start with the pre-filled defaults

Every provider module comes with its model parameters already set to the cheapest current, generally available model that is useful for its kind (chat: the cheapest tier with tool calling and streaming; embeddings: the cheapest current model with a sensible vector size; image, video and speech: the cheapest generally available model the adapter can call). Open Admin, Modules, enable the module, enter the credential from the table and save: the Configure dialog shows the default as the value of the field, and a module that never stored a model uses it at runtime (precedence: host setting, then tenant value, then this default). Pick another model any time; a stored value always wins.

Prices are list prices in USD, taken from the vendor page or live model list. The [bundled price catalog](token-pricing.md) holds an entry for every default that has a price (two entries, Vertex `text-embedding-005` and Pollinations `openai/tts-1`, are marked unverified there because the vendor states the price in another unit), so cost reporting covers them; image and video prices are per unit in the catalog and per token or second here, as each vendor states them. A guard test (`Lari.AI.Providers.Defaults.Tests`) fails when a default is empty, missing from the catalog, a retired model, or past an announced shutdown date.

Credentials only is true for most rows. A voice id is also needed for ElevenLabs and HeyGen, a project and application default credentials for Vertex, and a service URL for the local modules.

| Module | You enter | Pre-filled model(s) | Why this one | Price | Source |
| --- | --- | --- | --- | --- | --- |
| `openrouter` | API key | chat `google/gemini-3.5-flash-lite`; embeddings `openai/text-embedding-3-small` | Cheap tool-calling model that answered and called tools reliably in real runs. The earlier default `openai/gpt-oss-20b` costs less ($0.03 in, $0.13 out) but gave empty answers and tool arguments the runtime rejects. A paid model is the default because free models are limited to 20 requests a minute and 50 a day below 10 purchased credits; without credits, type `openrouter/free` instead | chat $0.30 in, $2.50 out per 1M tokens; embeddings $0.02 per 1M | [OpenRouter models API](https://openrouter.ai/api/v1/models) and [embedding models](https://openrouter.ai/api/v1/embeddings/models) |
| `anthropic` | API key | chat `claude-haiku-5-5` | Cheapest current Claude model, with tool use and streaming | $0.10 in, $0.50 out per 1M tokens for prompts up to 100,000 tokens ($0.50 and $2.50 above) | [Anthropic pricing](https://platform.claude.com/docs/en/about-claude/pricing) |
| `zai` | API key | chat `glm-4.7-flashx` | Cheapest paid GLM text model (`glm-4.6v-flashx` lists less but is a vision model). The free `glm-4.7-flash` and `glm-4.5-flash` have console-defined rate limits the docs do not publish. Tool calling is documented for the GLM-4.7 series, not for this variant by name. No embedding model is pre-filled (see the notes) | $0.07 in, $0.40 out per 1M tokens | [Z.ai pricing](https://docs.z.ai/guides/overview/pricing) |
| `google-gemini` | Gemini API key | chat `gemini-3.5-flash-lite`; embeddings `gemini-embedding-2`; image `gemini-nano-banana-2.1`; video `gemini-omni-1.2-flash` | Current flash-lite chat model; embedding model `gemini-embedding-2` (multimodal; `gemini-embedding-001` stays selectable and is cheaper); the image model has the lowest 1K price together with `gemini-3.1-flash-lite-image`; the only current video model | chat $0.30 in, $2.50 out per 1M tokens; embeddings $0.20 per 1M; image $0.0336 per 1K image; video about $0.07 per second at 720p | [Gemini API pricing](https://aistudio.google.com/docs/pricing), [Vertex pricing](https://cloud.google.com/vertex-ai/generative-ai/pricing) for the embedding price |
| `google` (Vertex AI) | Project ID and application default credentials | chat `gemini-3.5-flash-lite`; embeddings `text-embedding-005` | Same chat model as above; the cheapest Vertex text embedding that accepts the batched call this client sends | chat $0.30 in, $2.50 out per 1M tokens; embeddings about $0.025 per 1M (the page states it per count, so treat it as an estimate) | [Vertex pricing](https://cloud.google.com/vertex-ai/generative-ai/pricing), [model versions](https://docs.cloud.google.com/vertex-ai/generative-ai/docs/learn/model-versions) |
| `google-media` | Project ID and application default credentials | none | Google retired every Imagen model on 2026-06-30 and Veo availability differs per project, so you enter the model your project has | n/a | [model versions](https://docs.cloud.google.com/vertex-ai/generative-ai/docs/learn/model-versions) |
| `openai-media` | API key | image `gpt-image-2.6-flare` | Same token rates as `gpt-image-2` (shut down by OpenAI on 2027-02-10) and `gpt-image-2.5-flare`, newest of the family, no shutdown announced; token use per image can differ between versions. The cheaper `gpt-image-1-mini` shuts down on 2026-12-01 | $30 per 1M image output tokens, $8 per 1M image input tokens, $5 per 1M text input tokens | [OpenAI pricing](https://developers.openai.com/api/docs/pricing), [model page](https://developers.openai.com/api/docs/models/gpt-image-2.6-flare) |
| `openai-speech` | API key | speech `gpt-4o-mini-tts`, voice `alloy` | Cheapest OpenAI speech model (`tts-1` costs $15 per 1M characters, about the same per minute). OpenAI lists all three TTS models for shutdown on 2027-01-06 | $0.60 per 1M text tokens in, $12 per 1M audio tokens out | [OpenAI pricing](https://developers.openai.com/api/docs/pricing), [deprecations](https://developers.openai.com/api/docs/deprecations) |
| `elevenlabs-media` | API key and a voice id | speech `eleven_flash_v2_5` | Cheapest current model (50 percent lower than the multilingual models); `eleven_turbo_v2_5` is deprecated. No voice is pre-filled: pick one of your account's voices | $0.04 per 1K characters | [ElevenLabs models](https://elevenlabs.io/docs/overview/models); absolute price from the bundled catalog |
| `runway-media` | API key | video `gen4.5` | Cheapest model known to take both the text-to-video and the image-to-video requests this adapter sends (`gen4_turbo` costs 5 credits per second, but its text-to-video support is not documented) | 12 credits per second at $0.01 per credit, so $0.12 per second | [Runway pricing](https://docs.dev.runwayml.com/guides/pricing/) |
| `fal-media` | fal key | video `fal-ai/kling-video/v2.6/pro/image-to-video` | The adapter sends the Kling payload; this is the cheapest Kling model in the catalog | $0.07 per second without audio | [fal model page](https://fal.ai/models/fal-ai/kling-video/v2.6/pro/image-to-video) |
| `pollinations` | optional API key | chat `openai/gpt-oss-20b`; embeddings `openai-3-small`; image `zimage`; video `veo`; speech `openai/tts-1` | Healthy tool-calling chat model with by far the most traffic, within 10 percent of the cheapest listing (`nvidia/nemotron-3.5-lightning`, 32 requests so far); cheapest embedding and image models; `veo` is the video model this adapter's request shape is built for; `openai/tts-1` is the cheapest speech model that is free-tier usable and accepts the adapter's default voice, and OpenAI deprecates it on 2027-01-06 | chat 0.05 in, 0.18 out per 1M tokens; embeddings 0.015 per 1M; image 0.004 per image; video 0.08 per second; speech 15 per 1M characters (pollen, treated as USD) | [Pollinations model lists](https://gen.pollinations.ai/text/models) |
| `heygen-media` | API key and a voice id | none | HeyGen chooses the avatar and voice per account | n/a | n/a |
| `musetalk-media`, `voicestudio-media`, `comfyui-media` | your own service URL | `musetalk-1.5`; `tts-1` (VoiceStudio's alias for its active engine); none | Local services run on your hardware: no per-use price. ComfyUI needs your own workflow | n/a | n/a |
| `amazon` | AWS credentials | chat `global.amazon.nova-2-lite-v1:0`; embeddings `amazon.titan-embed-text-v2:0` | Nova 2 Lite is Amazon's cost-efficient current model with Converse, response streaming and client-side tool calling (AWS model card, lifecycle Active). The `global.` cross-region inference profile is the id that works from every Region the model is offered in (the model has no in-Region endpoint in `us-east-1`) and is 10 percent cheaper than the geographic profiles. Titan Text Embeddings V2 is the current Titan embedding model | Nova 2 Lite via `global.`: $0.30 in, $2.50 out per 1M tokens (geographic profiles $0.33 and $2.75); Titan V2: $0.02 per 1M tokens | [AWS Price List](https://pricing.us-east-1.amazonaws.com/offers/v1.0/aws/AmazonBedrock/current/us-east-1/index.json), [Nova 2 Lite model card](https://docs.aws.amazon.com/bedrock/latest/userguide/model-card-amazon-nova-2-lite.html) |

Notes on choices that are not simply "the cheapest":

- **OpenRouter** could default to the free router `openrouter/free`. It is not the default because an account without credits is limited to a few dozen requests a day, the model behind it changes, and several free models expire.
- **Z.ai embeddings**: the international Z.ai documentation lists no embedding model or price, so `EmbedModel` stays empty and the embedding client falls back to `Model`, which is a chat model. Set `EmbedModel` to an embedding model your account offers.
- **Embedding retries**: the retrieval and memory services repeat an embedding call that failed because the provider could not serve it now (an unreachable host, a timeout, HTTP 408, 429 or 5xx, or an error of the category `ModelUnavailable` or `RateLimited`), twice by default (`DefaultRagServiceFactory` argument `embeddingRetries`, 0 turns it off), with the doubling wait of the runtime's model call retry, the wait the provider asked for and jitter; a provider that asks for more than 60 seconds, a refusal of the request and an exhausted quota are not repeated. This holds for every embedding provider, whether or not its own client repeats a request.
- **Media request retries**: the Runway, MuseTalk, VoiceStudio, OpenAI image and transcription and Google media clients repeat a request once. A read (status polls, downloads through the same client) is repeated after a connection failure or HTTP 408, 429, 502, 503 or 504; a request that creates or changes something is repeated only after a 429, so an accepted job is never billed twice. The wait is the `Retry-After` of the answer (an answer that asks for more than 60 seconds is returned at once) or one second.
- **Vertex embeddings**: `gemini-embedding-001` is more durable (retirement not before 2028-05), but the Vertex REST documentation limits it to a single input text per request while this client sends batches of at most 100 inputs, so the default is `text-embedding-005`, which Google retires on 2027-04-01 together with `text-embedding-004`. Plan to move before then.
- **OpenAI speech**: all three OpenAI speech models (`gpt-4o-mini-tts`, `tts-1`, `tts-1-hd`) are listed for shutdown on 2027-01-06 and the named replacement is a realtime model, so the default stays until OpenAI offers a speech-endpoint replacement.
- **Gemini chat**: `gemini-3.1-flash-lite` lists a lower price ($0.25 in, $1.50 out) than the pre-filled `gemini-3.5-flash-lite`; the project keeps the newer model for both Google paths.
- **Runway** and **Pollinations video**: cheaper models exist (`gen4_turbo` on Runway; `wan-2.2-fast`, a fixed five-second silent 480p draft, and `p-video` on Pollinations), but none is documented to accept every request shape this adapter sends, and a first test that fails is worse than a higher price per second.
- **DefaultAgent**: the built-in agent follows the providers you configure. With `DefaultAgent:ChatClientName` empty (the default of the API host, Compose and Helm) it resolves its provider and model at run time, per tenant: the first module of `DefaultAgent:ProviderPreference` (default `anthropic, google-gemini, openrouter, amazon, google, openai, zai, pollinations, local-echo`) that is enabled for the tenant and fully configured wins, with that module's default model. A host setting pins it instead: use the module id and model of a row above, for example `OpenRouter` and `google/gemini-3.5-flash-lite`. See [Provider configuration reference](configuration-reference.md#default-agent-provider).

## Structured output by provider

An agent with a [response schema](../runtime/execution-loop.md#structured-output) makes the runtime set `ChatOptions.ResponseFormat` (`ChatResponseFormat.ForJsonSchema`) on every model call. Each chat client maps it as follows. A client never ignores the format: either it sends the schema in the form its API takes, uses the documented fallback, or refuses before sending with a non-retryable `InvalidRequest` error whose message starts with `[structured_output_unsupported]` and names the provider (`Exception.Data["lari.error_code"]` holds the code). With no response format (or `ChatResponseFormat.Text`) the request is exactly what it was before.

| Provider | Schema (`ForJsonSchema`) | Plain JSON (`ChatResponseFormat.Json`) | `Strict` flag |
| --- | --- | --- | --- |
| OpenRouter | `response_format: {type: "json_schema", json_schema: {name, strict, schema, description?}}` | `response_format: {type: "json_object"}` | Sent as `strict` |
| Z.ai | Fallback: `response_format: {type: "json_object"}` plus a system message carrying the schema (inserted after the agent's own system messages). This adapter sends no schema parameter to Z.ai (only JSON mode), so the runtime check on the final answer is the enforcement. | `response_format: {type: "json_object"}` | Not applicable |
| Anthropic | `output_config.format: {type: "json_schema", schema}`, merged with `output_config.effort` when both apply. Refused before sending when the model catalog reports `structured_outputs` as unsupported; a model whose support is unknown is sent as asked and the API answers. | Refused: the Messages API has no plain JSON mode | Not applicable, the API always enforces |
| Google Vertex AI | `generationConfig.responseMimeType = "application/json"` and `responseJsonSchema` (standard JSON Schema, not the OpenAPI subset) | `responseMimeType = "application/json"` only | Not applicable |
| AWS Bedrock | Converse `outputConfig.textFormat` of type `json_schema` with the name, description and schema text. Models that do not support it are rejected by the service and surface as the usual provider error. **Amazon Nova** (no service-level structured output) is the exception: no `textFormat` is sent; a system instruction that carries the schema (and asks for a single JSON value) is added after the agent's own system messages, the response is flagged `lari.bedrock.structured_output_degraded` (prompt-based, not guaranteed by the service) and the runtime check on the final answer is the enforcement, as for Z.ai. | Refused: Converse has no plain JSON mode | Not applicable |
| Pollinations | Refused before sending | Refused before sending | Not applicable |

**Schema sanitizing (Anthropic, Gemini).** The schema sent to the provider is a sanitized copy (`ProviderSafeSchema` in `Lari.AI.Core`); the original is untouched, so the runtime check of the final answer still uses the full schema and the bounds stay enforced. For Anthropic the copy loses `minimum`, `maximum`, `exclusiveMinimum`, `exclusiveMaximum`, `multipleOf`, `minLength`, `maxLength`, `maxItems`, `minItems` above 1, `uniqueItems`, `contains`, `minProperties`, `maxProperties`, `not` and any `additionalProperties` other than `false` (the API answers HTTP 400 for them), and `oneOf` is sent as `anyOf`. For Gemini only `minLength` and `maxLength` are dropped (the service ignores them). A schema that refers to itself recursively is not rewritten; Anthropic rejects it, so flatten it.

There is no OpenAI chat client in this repository (the OpenAI package covers image generation and speech), so nothing maps there. Notes: schema dialects differ by provider (strict modes typically want `additionalProperties: false` on every object, and some models reject tools combined with a JSON response); a provider that rejects a schema or a combination answers with its own error, which surfaces unchanged. Which models of a provider support a schema is the provider's to say and is not checked here, except for the Anthropic model catalog flag above. The mapping is covered by contract tests with fake handlers or clients; it has not been run against the live services.

## OpenRouter (`Lari.AI.Providers.OpenRouter`)

The OpenRouter adapter calls its model API. Model IDs are supplied by configuration, and its chat client can query the provider catalog.

### Features

- `IChatClient` implementation for chat completions with streaming.
- `IEmbeddingGenerator` implementation for vector embeddings.
- `ILariModelProvider` for dynamic model listing.
- `OpenRouterPricingProvider` for real-time cost calculation (including prompt cache breakdown).
- `MaxLengthLimitingStream` wraps streaming responses with a 50 MB cap to prevent unbounded memory growth.
- Error normalization to `LariErrorCategory`.

### Configuration

```json
{
  "Modules": {
    "openrouter": {
      "ApiKey": "YOUR_API_KEY",
      "Model": "google/gemini-3.5-flash-lite",
      "BaseUrl": "https://openrouter.ai/api/v1"
    }
  }
}
```

### DI Registration

```csharp
services.AddOpenRouter();
```

`AddOpenRouter()` registers the module descriptor, tenant-aware chat and
embedding factories, the host-configured `OpenRouterChatClient`, an
`IPricingProvider`, and a keyed embedding generator (`"openrouter"`). It does
not register that generator as the unkeyed default; call
`AddOpenRouterDefaultEmbeddingGenerator(...)` when OpenRouter should be the
host-wide default, and provide a fallback for a missing API key. The
parameterless overload is the tenant-aware option; the
`Action<OpenRouterOptions>` overload applies eager host-wide options.

**Named HTTP client.** The host-configured clients and the tenant-aware chat
and embedding factories all use the one named client `lari-openrouter`
(`OpenRouterChatClientFactory.HttpClientName`), so a customization attached to
that name (for example `ConfigurePrimaryHttpMessageHandler`) applies to every
client. `AddOpenRouter()` registers it with a handler that never follows a
redirect (the API key cannot be sent to another host) and no default headers:
the key and the per-tenant timeout are set on each client by its owner.

**Endpoint policy.** The base URL (tenant or host-wide) must be an https URL
on a host the operator lists in `Lari:Providers:OpenRouter:AllowedBaseHosts`
(default `openrouter.ai`; comma-separated or indexed children; an exact name or
a subdomain; an IP literal or `localhost` only by exact entry), checked by
`ProviderEndpointPolicy` before a chat client or embedding generator is built.
A rejected URL throws `ArgumentException` naming the host, never the key. A
host-wide `Modules:openrouter:BaseUrl` outside the list fails when the options
are first resolved. **Breaking:** a tenant that uses another OpenRouter-compatible
gateway needs the operator to list its host.

### Live tests (OpenRouter)

The opt-in suite `Lari/Lari.AI.Providers.OpenRouter.Tests/Live/OpenRouterLiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. Its dry run uses a local fake upstream. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md#openrouter-suite).

| Step | Scenario |
| --- | --- |
| 1 | `ListsModels`: a non-empty model list; whether the configured model is listed; the pricing catalog parses to more than the free alias |
| 2 | `AnswersAShortPrompt`: 64 output tokens, positive usage, finish reason recorded |
| 3 | `StreamsAShortAnswer`: text deltas and a finish reason; whether usage arrives in the stream |
| 4 | `CallsATool`: one `get_time` call and a text answer after the result is replayed (opt-in) |
| 5 | `EmbedsOneString`: a vector of positive length, the same length on two calls (needs an embedding model) |
| 6 | `RejectsABadKey`: `Unauthorized`, the key absent from the message |

## Z.AI (`Lari.AI.Providers.ZAI`)

The Z.AI adapter implements its Chat Completions and embedding interfaces and exposes the provider model catalog.

### Features

- `IChatClient` implementation with streaming.
- `ILariModelProvider` for model listing.
- `ZAIPricingProvider` for real-time cost calculation.
- `ZAIEmbeddingGenerator` for embeddings.
- `MaxLengthLimitingStream` with a 50 MB cap.
- Error normalization with bounded error messages (2,000 char max).

### Configuration

```json
{
  "Modules": {
    "zai": {
      "ApiKey": "YOUR_API_KEY",
      "Model": "glm-4.7-flashx",
      "BaseUrl": "https://api.z.ai/api/paas/v4"
    }
  }
}
```

### DI Registration

```csharp
services.AddZAI();
```

`AddZAI()` registers the `zai` module descriptor and tenant-aware client
factories, plus a host-configured `ZAIChatClient` exposed as `IChatClient` and
`ILariModelProvider`, a pricing provider and a keyed embedding generator
(`"zai"`). The embedding generator is not registered as an unkeyed default.
The parameterless overload reads configuration for tenant-aware resolution;
the `Action<ZAIOptions>` overload applies eager host-wide options.

**Named HTTP client.** The host-configured clients and the tenant-aware chat
and embedding factories all use the one named client `lari-zai`
(`ZAIChatClientFactory.HttpClientName`). `AddZAI()` registers it with a handler
that never follows a redirect and no default headers (the key is set on each
client by its owner), so a customization attached to that name applies to every
client.

**Endpoint policy.** The base URL (tenant or host-wide) must be an https URL on
a host the operator lists in `Lari:Providers:ZAI:AllowedBaseHosts` (default
`api.z.ai`; comma-separated or indexed children; an exact name or a subdomain;
an IP literal or `localhost` only by exact entry), checked by
`ProviderEndpointPolicy` before a chat client or embedding generator is built.
A rejected URL throws `ArgumentException` naming the host, never the key. A
host-wide `Modules:zai:BaseUrl` outside the list fails when the options are
first resolved. **Breaking:** a tenant that uses a self-hosted Z.AI-compatible
proxy needs the operator to list its host.

### Live tests (Z.AI)

The opt-in suite `Lari/Lari.AI.Providers.ZAI.Tests/Live/ZaiLiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. Its dry run uses a local fake upstream. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md#zai-suite).

| Step | Scenario |
| --- | --- |
| 1 | `ListsModels`: a non-empty list (static in this adapter); whether the configured model has a seeded price |
| 2 | `AnswersAShortPrompt`: 64 output tokens, positive usage, finish reason recorded |
| 3 | `StreamsAShortAnswer`: text deltas and a finish reason; whether usage arrives in the stream |
| 4 | `CallsATool`: one `get_time` call and a text answer after the result is replayed (opt-in) |
| 5 | `EmbedsOneString`: a vector of positive length, the same length on two calls (needs an embedding model) |
| 6 | `RejectsABadKey`: `Unauthorized`, the key absent from the message |

## Google Vertex AI (`Lari.AI.Providers.Google`)

Google Cloud Vertex AI adapter for Gemini models.

### Features

- `IChatClient` implementation with streaming via the Vertex AI gRPC API.
- `IEmbeddingGenerator` implementation for vector embeddings.
- `ILariModelProvider` for model listing.
- Registered as keyed service `"google"`.

### Configuration

```json
{
  "Modules": {
    "google": {
      "ProjectId": "my-gcp-project",
      "Location": "us-central1",
      "ModelId": "YOUR_VERTEX_MODEL_ID"
    }
  }
}
```

A tenant module never uses the host's credentials unless the operator allows it, see [Host credentials and tenants](#host-credentials-and-tenants). Authentication uses Google Cloud Application Default Credentials (ADC). Set `GOOGLE_APPLICATION_CREDENTIALS` or run on a GCP environment with a service account attached. The module also declares `EmbedModel`, `ApiEndpoint`, `ModelPublisher`, `ModelPath`, `CachedContent` and `SafetySettings`; see the [configuration reference](configuration-reference.md#google-vertex-ai-google).

### DI Registration

```csharp
services.AddVertexAIChatClient();
```

The parameterless overload reads the `Modules:google:*` values for
tenant-aware resolution. The `Action<VertexAIOptions>` overload configures a
host-wide client; use it only when that is the intended scope.

`ApiEndpoint` is an optional tenant-resolved override; otherwise the SDK uses
`{Location}-aiplatform.googleapis.com`. The provider URI in the client metadata
follows the same priority: `https://{ApiEndpoint}` when an endpoint is set,
otherwise the regional host. A missing or blank `ProjectId` makes the chat and
embedding factories throw a `LariException` (invalid request) that names
`ProjectId`; the tenant-aware provider turns it into the "enabled but not
configured" error. Every other provider factory behaves the same way: a missing or
blank required parameter (an `ApiKey`, a `ProjectId`, a ComfyUI `BaseUrl`) or an
invalid value throws a `LariException` of category invalid request that names the
parameter and never echoes a value; only a base URL rejected by the host policy
(`ArgumentException`) and an unsupported module name keep their types. The client uses Application Default
Credentials, which go to that endpoint, so the endpoint is checked against the
operator list `Lari:Providers:GoogleVertex:AllowedApiEndpoints` (default
`googleapis.com`, which covers `aiplatform.googleapis.com` and
`{region}-aiplatform.googleapis.com`; comma-separated or indexed children)
before the chat client or embedding generator is built and before ADC is
resolved. The value is normalized first (`host`, `host:443` and `https://host`
are the same endpoint; `http` and user info are refused), the endpoint derived
from `Location` is checked the same way, and a host-wide `Modules:google:ApiEndpoint`
outside the list fails when the options are first resolved. An IP literal or
`localhost` needs an exact entry. **Breaking:** a tenant that uses private
service connect or another non-Google endpoint needs the operator to list it.

The module descriptor declares `gemini-3.5-flash-lite` and
`text-embedding-005` as defaults for chat and embeddings. The former defaults
`gemini-1.5-pro` (retired by Google in 2025) and `text-embedding-004` (retiring on 2027-04-01, together with `-005`) are
no longer used. A tenant that never saved an embedding model and indexed documents with `text-embedding-004` must set `EmbedModel` back to it or re-embed, because the vectors of the two models are not compatible. `gemini-embedding-001` is not offered here: its Vertex endpoint takes one input per call and this client batches. Model availability
in a given project or region is provider-side and is not verified by the
package tests; override these IDs when they are unavailable.

The model list of the module is the project's own Model Registry entries plus a
static list of the current generally available Gemini ids, because the project
listing never returns Google's publisher models. The adapter maps thought parts to
reasoning (never answer text), keeps the thought signature of a `functionCall`
part and sends it back with the call (Gemini 3 and later require it), reports
thinking tokens as output and as reasoning tokens, turns a blocked prompt into a
content filter finish, never reports a malformed call as a tool call, and sends
images, audio and PDFs as inline data. Without a Gemini API key, use this module
for Gemini on Google Cloud; with an AI Studio key use [`google-gemini`](gemini.md).

**Tool schemas, model id, thinking and tool failures.** A function's JSON Schema is sent unchanged as `parametersJsonSchema` (not the OpenAPI `parameters` subset, which dropped nullable types such as `["string","null"]`, `$ref`/`$defs`, `oneOf` and `const`); a function without parameters sends none. Every response and streaming update, the usage update included, carries the model the request asked for (the agent's model, else the module's), never the service's `modelVersion`, so the price lookup is by exact id. `ReasoningEffort` becomes a `thinkingLevel` on Gemini 3 and later and a `thinkingBudget` on `gemini-2.5*` ids (none 0, or 128 on Pro, low 1024, medium 8192, high 24576, extra high 24576 or 32768 on Pro; [Google's thinking guide](https://ai.google.dev/gemini-api/docs/thinking)); thought summaries are requested only for a reasoning output of `Summary` or `Full`, so an effort alone returns none. A tool result that carries an exception is sent to the model as `{"error": message}`. These tables are unverified against the live service.

### Live tests (Vertex AI)

The opt-in suite `Lari/Lari.AI.Providers.Google.Tests/Live/VertexLiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. Its dry run uses in-process fakes of the SDK clients. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md#vertex-ai-suite).

| Step | Scenario |
| --- | --- |
| 1 | `ListsModels`: the project model list (it may be empty or exclude the configured model, which is recorded) |
| 2 | `AnswersAShortPrompt`: 64 output tokens, positive usage, finish reason recorded |
| 3 | `StreamsAShortAnswer`: text deltas, a finish reason and the final usage |
| 4 | `CallsATool`: one `get_time` call and a text answer after the result is replayed |
| 5 | `EmbedsOneString`: a vector of positive length, the same length on two calls (needs an embedding model) |
| 6 | `RejectsABadCredential`: a project that does not exist maps to a stable category and the message carries no key, token, account number or real project id |

## Pollinations (`Lari.AI.Providers.Pollinations`)

Pollinations is an OpenAI-compatible, multimodal provider with dynamic model
discovery. The adapter keeps model capabilities in provider metadata instead
of hardcoding model names.

### Features

- `IChatClient` with streaming and tool-call payloads.
- `IEmbeddingGenerator` for `/v1/embeddings`.
- `PollinationsModelCatalog` merging `/v1/models` and capability catalogs.
- `IPricingProvider` backed by catalog pricing metadata.
- Image generation/editing, video/image-to-video and text-to-speech factories. Speech returns the audio bytes in `SpeechSynthesisResult.Content` and leaves `StorageKey` empty.
- Conservative retry handling for `429`, `502`, `503` and `504`, honoring `Retry-After`.

### Configuration and DI Registration

```json
{
  "Modules": {
    "pollinations": {
      "ApiKey": "${POLLINATIONS_API_KEY}",
      "Model": "google/gemini-3.5-flash-lite",
      "ImageModel": "zimage",
      "VideoModel": "veo"
    }
  }
}
```

```csharp
services.AddPollinations(options =>
{
    options.ApiKey = Configuration["POLLINATIONS_API_KEY"] ?? string.Empty;
    options.Model = "openai";
});
```

The canonical module name is `pollinations`; tenant-aware hosts can resolve
its chat, embedding, image, video and speech factories through the existing
Lari.AI provider runtime. `BaseUrl` defaults to `https://gen.pollinations.ai` and
can be stored per tenant, but it must be an https URL on a host the operator
lists in `Lari:Providers:Pollinations:AllowedBaseHosts` (default
`gen.pollinations.ai`; comma-separated or indexed children; checked by
`ProviderEndpointPolicy` in all five tenant factories before a client is built).
If a tenant supplies `ApiKey`, the transport sends it as a bearer token to that
host only: the named client `lari-pollinations` never follows a redirect, and a
rejected URL throws `ArgumentException` naming the host, never the key.
**Breaking:** a tenant that uses another Pollinations-compatible host needs the
operator to list it.

### Live tests (Pollinations)

The opt-in suite `Lari/Lari.AI.Providers.Pollinations.Tests/Live/PollinationsLiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. Its dry run uses a local fake upstream. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md#pollinations-suite).

| Step | Scenario |
| --- | --- |
| 1 | `ListsModels`: a non-empty catalog; whether the configured model is listed; how many models carry a price |
| 2 | `AnswersAShortPrompt`: 64 output tokens, positive usage, finish reason recorded |
| 3 | `StreamsAShortAnswer`: text deltas and a finish reason; whether usage arrives in the stream |
| 4 | `CallsATool`: one `get_time` call and a text answer after the result is replayed |
| 5 | `EmbedsOneString`: a vector of positive length, the same length on two calls (needs an embedding model) |
| 6 | `RejectsABadKey`: `Unauthorized`, the key absent from the message |
| 7 | `GeneratesOneSmallImage`: one non-empty image, an `image/*` content type and a known signature |
| 8 | `SynthesizesAShortPhrase`: non-empty audio with an `audio/*` content type |

## AWS Bedrock (`Lari.AI.Providers.Amazon`)

AWS Bedrock adapter for foundation models (Nova, Claude, Titan embeddings, etc.).

### Features

- `IChatClient` implementation via the Bedrock Runtime API.
- `IEmbeddingGenerator` implementation for Titan embeddings.
- `ILariModelProvider` for model listing.
- Registered as keyed service `"amazon"`.

### Configuration

```json
{
  "Modules": {
    "amazon": {
      "Region": "us-east-1",
      "ModelId": "YOUR_BEDROCK_MODEL_ID"
    }
  }
}
```

A tenant module without credentials of its own is refused before this chain is reached, see [Host credentials and tenants](#host-credentials-and-tenants). The chat client resolves credentials in this order: an explicit `AccessKey` and `SecretKey` pair (setting only one throws a `LariException` of category invalid request; an optional `SessionToken` turns it into temporary session credentials, and a `SessionToken` without both keys is rejected by the options validator and throws the same `LariException`), then a named shared profile in `ProfileName` (host configuration only; an unknown profile throws it too), and otherwise the standard AWS SDK credential chain (profile, environment, IAM role). The embedding generator uses the key pair when both are set and the SDK chain otherwise; it does not read `ProfileName`. The host also accepts `AWS_ACCESS_KEY`, `AWS_SECRET_KEY`, `AWS_SESSION_TOKEN`, `AWS_REGION` and `AWS_MODEL_ID` as configuration keys when the matching `Modules:amazon:*` key is unset; note that these are not the SDK's own `AWS_ACCESS_KEY_ID`/`AWS_SECRET_ACCESS_KEY` variables, which the SDK chain reads independently. `SessionToken` is applied by both the chat client and the embedding generator, so temporary STS credentials supplied through module configuration work for both; they are not refreshed automatically. The `EndpointOverride` (a tenant or host value) becomes the `ServiceURL` of the signed AWS requests, so it is checked against the operator list `Lari:Providers:Bedrock:AllowedEndpointHosts` (default `amazonaws.com` and `amazonaws.com.cn`, which also cover VPC endpoints such as `vpce-...amazonaws.com`) before any credential is resolved: the value is normalized (scheme, port and path ignored), a scheme other than https and user info are refused, and an IP literal or `localhost` needs an exact entry. A host-wide `Modules:amazon:EndpointOverride` outside the list fails when the options are first resolved. The embedding generator does not read `EndpointOverride`. **Breaking:** a tenant that uses a non-default endpoint outside those domains needs the operator to list its host. The full parameter list is in the [configuration reference](configuration-reference.md#aws-bedrock-amazon).

### Default models

A tenant that stores no model uses `global.amazon.nova-2-lite-v1:0` for chat and `amazon.titan-embed-text-v2:0` for embeddings. The `global.` prefix is a cross-region inference profile, so the AWS principal needs `bedrock:InvokeModel` and `bedrock:InvokeModelWithResponseStream` on the inference profile and on the foundation model in every Region the profile can route to, and the account must be allowed to use cross-Region inference; without it Bedrock answers with an access-denied error. A model id you set yourself (a bare id, `us.`, `eu.` or an application inference profile ARN) is used as given. Titan V2 returns 1024-dimensional vectors by default and Titan V1 returned 1536, so a RAG collection that was indexed with the old default must be re-indexed or keep `EmbedModel` set to `amazon.titan-embed-text-v1`.

AWS lists Nova 2 Lite without Bedrock structured outputs ([model card](https://docs.aws.amazon.com/bedrock/latest/userguide/model-card-amazon-nova-2-lite.html)). An agent that asks for a JSON schema response on a Nova model therefore gets the prompt-based fallback instead of an error: no `outputConfig.textFormat`, a system instruction with the schema text, the response property `lari.bedrock.structured_output_degraded`, and the runtime validating the final answer against the schema (a drifting model fails the run with `structured_output_invalid`). The service does not guarantee the shape; choose a Claude model when it must. Plain JSON (`ChatResponseFormat.Json`) on Nova gets the same instruction without a schema. The rule applies to every Amazon Nova id; only the Nova 2 Lite card was read.

### DI Registration

```csharp
services.AddBedrockChatClient();
```

The parameterless overload reads `Modules:amazon:*` for tenant-aware
resolution. The `Action<BedrockOptions>` overload configures a host-wide
client; use it only when that is the intended scope.

### Model-specific behavior (AWS Bedrock)

The adapter shapes each Converse request from the model id, with any inference-profile prefix (`us.`, `eu.`, `apac.`, `global.`) or foundation-model ARN removed (`BedrockModelRules`). The rules follow the AWS user guide pages for [adaptive thinking](https://docs.aws.amazon.com/bedrock/latest/userguide/claude-messages-adaptive-thinking.html), [extended thinking](https://docs.aws.amazon.com/bedrock/latest/userguide/claude-messages-extended-thinking.html) and [prompt caching](https://docs.aws.amazon.com/bedrock/latest/userguide/prompt-caching.html), and the Converse and `OutputConfig` API references. The offline tests pin the request shape, not the service's answer; the opt-in live suite checks it against the service. An id the table does not know, including an application inference profile ARN, is sent without model-specific fields; set `ReasoningStyle` to `Adaptive` or `Budget` for such an ARN. Two choices follow the API reference rather than an AWS example: the effort level is sent as the native `outputConfig.effort` (the adaptive-thinking page shows it inside `additionalModelRequestFields.output_config`), and Claude models that the AWS caching table does not list (Sonnet 4.5 and older) get 5-minute `cachePoint`s whenever the operator turns `PromptCaching` on. The embedding generator does not read `ApiKey`.

| Agent setting | Claude Opus 4.7 and later, Sonnet 5, every Claude 5 model | Claude Opus 4.6 and Sonnet 4.6 | Older Claude (4, 4.5, 3.7) | Other vendors |
| --- | --- | --- | --- | --- |
| `reasoningEffort` low to extra high | `thinking: {type: adaptive}` and `outputConfig.effort` (`xhigh` only on Opus 4.7 and later) | adaptive as the left column; extra high becomes `max`, which the model lists instead of `xhigh` | `thinking: {type: enabled, budget_tokens}` of 1024, 4096, 16384 or 32768; `max_tokens` is raised above the budget when unset, and the budget is lowered below it or skipped when it cannot fit | no reasoning field |
| `reasoningEffort` none | `thinking: {type: disabled}`; `between_tools` on Sonnet 5.5; nothing on Opus 5.5, Sonnet 5.6, Fable and Mythos, which cannot turn thinking off (flagged) | `disabled` | nothing (thinking is off unless asked for) | nothing |
| `reasoningOutput` | `display` is `omitted` for none and `summarized` otherwise (Claude 5 returns empty thinking text by default) | same | not sent | not sent |

`temperature`, `top_p` and `top_k` are dropped for every model that no longer accepts them, whether or not thinking is on: Claude Opus 4.7 and later and every Claude 5 model (AWS model card for Opus 4.7, "Sampling parameters no longer supported"; the direct Anthropic provider removes them for the same models), reported as `lari.bedrock.sampling_dropped`. On the other Claude models they are dropped while thinking is on. A required tool call fails locally with an invalid-request error (or becomes automatic tool choice when `ForcedToolChoicePolicy` is `Auto`) when the request asks for thinking, which the AWS extended-thinking page says does not support forced tool use, and for the models that always reject it: Fable, Mythos, Opus 5.5, Sonnet 5.5 and Sonnet 5.6 (the same list the direct Anthropic provider uses, from Anthropic's error documentation; the runtime itself never sends a required tool mode). Claude 4.5 and later take `temperature` or `top_p`, not both: `top_p` is dropped (the AWS warning names Sonnet 4.5 and Haiku 4.5; the rule is applied from 4.5 on and is not verified for the later models). Each adjustment is reported on the response as a `lari.bedrock.*` additional property.

- **Reasoning blocks.** A signed reasoning block, and a redacted one (`redactedContent`), are kept as one framed unit per block in `TextReasoningContent.ProtectedData`, so a turn with several thinking blocks, which the runtime concatenates, is returned to Bedrock block by block and ahead of the tool call. Reasoning without a signature, and the protected data of the Anthropic and OpenRouter adapters, are dropped on replay because Claude cannot validate them; a Vertex thought signature is plain base64, cannot be told from a Bedrock signature and would be forwarded.
- **Prompt caching.** Off by default. With `PromptCaching`, `cachePoint` checkpoints go after the system prompt, the last tool (Claude only) and the last message, at most three of the four a model allows. The one-hour TTL is sent only for Claude 4.5 and later except Sonnet 4.5, the models the AWS table lists with 5 minutes and 1 hour; others fall back to 5 minutes. Bedrock's own minimums apply (512 tokens for Opus 5, Opus 5.5, Sonnet 5.5, Sonnet 5.6, Haiku 5.5, Fable and Mythos; 1,024 for Sonnet 5, Sonnet 4.6 and Opus 4.8; 4,096 for Opus 4.7, Opus 4.6, Opus 4.5 and Haiku 4.5); below it the call succeeds without caching, and a prompt clearly under the minimum is flagged `lari.bedrock.cache_below_minimum`. Nova accepts system and message checkpoints (5 minutes). `usage.cacheReadInputTokens` is reported as the cached input count, `cacheWriteInputTokens` as `cache_write_input_tokens` and the one-hour part of `usage.cacheDetails` as `cache_write_1h_input_tokens`; `inputTokens` already excludes both. The seeded Bedrock prices have no one-hour write rate (it is not on a page that could be checked), so one-hour writes are priced at the 5-minute rate until a rate is added.
- **Messages.** Consecutive turns of one role are merged (Converse requires alternation; tool results come first in a user turn); images (PNG, JPEG, GIF, WebP) and documents (PDF, CSV, DOC, DOCX, XLS, XLSX, HTML, TXT, MD) are sent as bytes or from an `s3://` URI, with a document name Converse accepts; an http(s) URL is refused with an explanation. A tool result that is a JSON object is sent as `json`, everything else as `text`. A required tool call without a name is `toolChoice.any`.
- **Stop reasons.** `end_turn` and `stop_sequence` are stop, `max_tokens` and `model_context_window_exceeded` are length, `tool_use` is tool calls, `content_filtered` and `guardrail_intervened` are content filter, and `malformed_model_output` and `malformed_tool_use` pass through under their own name. A streamed tool call cut off by the output ceiling is not run; it is reported as `lari.bedrock.truncated_tool_call`.
- **Service tier, latency, retries, API key.** `ServiceTier` and `Latency` map to Converse `serviceTier` and `performanceConfig`. `ServiceTier` can be set per agent: the cost of a call is the price of the tier the response reports (the `lari.bedrock.service_tier` note, also on the usage update of a stream), so a `priority` call is billed at the catalog's priority price and a `flex` call at the flex price, and the tier is stored on the ledger row. A tier with no verified catalog price (`reserved`, or a model whose priority or flex rate is not in the catalog) is recorded as unpriced, never at the standard rate; an operator price override is a standard price, so a non-default tier of an overridden model is unpriced too. `Latency` stays operator-only: latency-optimized inference has its own price that cost recording does not apply. The AWS SDK retry mode is `Standard` (or `Adaptive`), so throttled calls back off with jitter for `MaxRetries` attempts. `ApiKey` (also `AWS_BEARER_TOKEN_BEDROCK` as a host key) authenticates with a bearer token through the SDK's `httpBearerAuth` scheme.
- **Model list.** The list joins the Region's on-demand foundation models with the system-defined inference profiles and their capabilities (thinking style, effort levels, caching); most current Claude models can only be called through a profile. Without `bedrock:ListInferenceProfiles` the foundation models are listed; without `bedrock:ListFoundationModels` a static list of current Claude profile ids with the `us.` prefix is returned (`BedrockModelCatalog.FallbackIds`, derived from the AWS model id table of 2026-11-25; use your Region's prefix).
- **Nova 2 reasoning.** Reasoning is off by default on Nova 2. `reasoningEffort` low, medium or high becomes `additionalModelRequestFields.reasoningConfig: {type: enabled, maxReasoningEffort}` ([Nova 2 Converse guide](https://docs.aws.amazon.com/nova/latest/nova2-userguide/using-converse-api.html)); extra high becomes `high` (`lari.bedrock.effort_adjusted`), none or no setting sends nothing, and an output setting alone means `medium`. At `high` effort the service rejects `temperature`, `top_p` and `top_k`, so they are dropped then (`lari.bedrock.sampling_dropped`); low and medium keep them. Nova 1 models take no reasoning field. The reasoning text of Nova 2 comes back as `[REDACTED]`.
- **Not mapped.** Converse has no `disable_parallel_tool_use` (an agent that forbids parallel tool calls is flagged `lari.bedrock.parallel_tool_calls_not_restrictable`), no tool-choice `none` (tools are omitted instead), and the per-turn effort beta, the thinking `updates` display and thinking-token counts are not used.

### Live tests (AWS Bedrock)

The opt-in suite `Lari/Lari.AI.Providers.Amazon.Tests/Live/BedrockLiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. Its dry run uses in-process fakes of the SDK clients. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md#aws-bedrock-suite).

| Step | Scenario |
| --- | --- |
| 1 | `ListsModels`: the foundation model list; whether the configured model is listed |
| 2 | `AnswersAShortPrompt`: 64 output tokens, positive usage, finish reason recorded |
| 3 | `StreamsAShortAnswer`: text deltas, a finish reason and the final usage |
| 4 | `CallsATool`: one `get_time` call and a text answer after the result is replayed |
| 5 | `EmbedsOneString`: a vector of positive length, the same length on two calls (needs an embedding model) |
| 6 | `RejectsABadCredential`: a model the account cannot use maps to a stable category and the message carries no key, token, account number or ARN |

## Host credentials and tenants

The Vertex AI modules (`google`, `google-media`) authenticate with the Application Default Credentials of the host, and an `amazon` module without credentials would use the AWS credential chain of the host. A module built from tenant configuration does not borrow them by default: it is refused with an invalid request error. The `amazon` module works when it has its own access key pair or Bedrock API key (or a profile set by the operator). To lend the host credentials to tenants, the operator sets, per module family:

| Host configuration key | Modules |
| --- | --- |
| `Lari:Providers:Bedrock:AllowHostCredentials` | `amazon` chat and embeddings |
| `Lari:Providers:GoogleVertex:AllowHostCredentials` | `google` chat and embeddings |
| `Lari:Providers:GoogleMedia:AllowHostCredentials` | `google-media` image and video |

With the Vertex switches on, a tenant chooses the Google Cloud project the host's identity is used in. The clients the host registers for itself are not affected.

The Bedrock price table lists the foundation models of the account only when the host has an AWS identity it can name: the module's own key pair, API key or profile, `AWS_ACCESS_KEY_ID`, `AWS_PROFILE`, a web identity token file, container credentials, or `Lari:Providers:Bedrock:AllowHostCredentials`. Otherwise the built-in prices are used, so a host outside AWS never probes the instance metadata address. A host that relies on an EC2 instance role sets `AllowHostCredentials` to keep the regional price list.

## Anthropic (`Lari.AI.Providers.Anthropic`)

In the module Configure dialog the `Model` parameter is labelled "Default model" and offers the models this provider lists (`GET /api/admin/modules/anthropic/model-options`, the same catalog as below), with a custom id entry; the prompt-caching flags are switches, the cache lifetime and mode, the forced tool choice policy and the default effort are selects, and the retry and timeout values are bounded numbers. An agent's own model always wins over the module default; see [which model is used](../modules/index.md#which-model-is-used-agent-module-default-host-default).

Adapter for the Anthropic Messages API. `BaseUrl` defaults to `https://api.anthropic.com` and can point to a compatible gateway whose host the operator lists in `Lari:Providers:Anthropic:AllowedBaseHosts` (default `api.anthropic.com`; an exact name or a subdomain; an IP literal or `localhost` only by exact entry). The base URL must be https; `http` is accepted only for a loopback host listed by its exact name when `Lari:Providers:Anthropic:AllowInsecureLoopback=true`. A rejected URL throws `ArgumentException` naming the host, never the key, before any request. The adapter never follows redirects: the named client `lari-anthropic` and the client the adapter builds itself have automatic redirects off, and a 301, 302, 303, 307 or 308 answer fails with `ProviderError` and `Data["anthropic.error_code"] = "unexpected_redirect"` (the `Location` value is never followed, logged or reported, and is not retried). A caller who passes its own `HttpClient` to the public constructor must configure it not to follow redirects, and the public `AnthropicChatClient` constructor requires an https base URL (an http loopback URL only with `AnthropicOptions.AllowInsecureLoopback`). If the host does not pin `Modules:anthropic:BaseUrl`, the tenant's stored module value can still choose among the listed hosts.

### Features

- `IChatClient` implementation with streaming, tool calls and usage reporting.
- Prompt caching, on by default and switched off with `PromptCaching = false`: automatic top-level breakpoint or explicit breakpoints, five-minute or one-hour TTL, a minimum-length hint and a cache-inactive signal (see Prompt caching).
- Adaptive extended thinking from `ChatOptions.Reasoning`; reasoning text streams as deltas, while signed and redacted blocks are preserved in history order for request replay and signatures are not exposed in public events.
- `AnthropicPricingProvider` for cost calculation.
- `ChatOptions.StopSequences`, base64/URL image inputs and base64 PDF inputs are mapped to Messages API content blocks.
- Streaming usage includes cache-read/cache-write details and thinking tokens; model listing follows paginated catalog responses.
- **Usage and cache hit rate.** `UsageDetails.InputTokenCount` is Anthropic's `input_tokens`, which counts only the input after the last cache breakpoint (not the cache tokens); `CachedInputTokenCount` is `cache_read_input_tokens`, the cache writes are in `AdditionalCounts["cache_write_input_tokens"]`, and `TotalTokenCount` is the sum of the four. The hit rate of a call is therefore `cache_read / (input + cache_read + cache_write)` (`ModelCallTelemetry.CacheHitRatio`, defined for the `anthropic` provider only because other providers report an input figure that may include the cached tokens). It is shown as `Cache hit: NN%` in the usage text of a run event and as the span attribute `lari.model.usage.cache_hit_ratio`; for dashboards the counter `lari.model.tokens` (labels `provider`, `model`, `direction` = `input`, `cache_read`, `cache_write`) gives the same ratio over any period, and the usage report lists `cacheReadTokens` and `cacheWriteTokens` per day, agent, model and execution. The ratio is only meaningful with `PromptCaching` on.
- **Message threads (beta, off by default).** With `AnthropicOptions.MessageThreads`, a request that extends the previous one sends only the new messages (`message-threads-2026-08-12`). A change of the system text, tools, model or other fixed field, or a rewritten history, starts a new thread, and a continuation the API refuses is repeated in full. Anthropic holds the thread in memory for up to an hour (usually plan for five minutes), so it is **not eligible for zero data retention**. Not used with batches, server-side compaction or context editing, code execution, or a host other than `api.anthropic.com`.
- **Thinking blocks and the request prefix.** A signed thinking block is bound to the system text, the tools and the earlier messages it was produced for. The runtime keeps the request append-only between rounds (see [stable request prefix](../runtime/execution-loop.md#stable-request-prefix-across-rounds)). If Anthropic still answers 400 with a different-conversation, invalid-signature or prefix-mismatch message, the client repeats the request once without the thinking blocks and reports `lari.anthropic.thinking_blocks_dropped` (a response note, and a counter of the same name with label `reason="binding_mismatch"`, expected to stay at zero). A compaction rewrites the history, so the runtime clears the signed payload of the messages it keeps (see [Stable request prefix across rounds](../runtime/execution-loop.md#stable-request-prefix-across-rounds)) and the client does not replay a stale block; whether Anthropic accepts an assistant tool-use turn without its thinking block while thinking is enabled, and whether appending a tool at the end of the list alone keeps the signatures valid, have not been run against the live API (owner-run measurement R06-3).
- Model catalog with capabilities: each listed model carries `Lifecycle`, `DeprecatedAt`, `RetiresAt`, capability flags (`thinking.adaptive`, `thinking.enabled`, `thinking.disabled`, `image_input`, `pdf_input`, ...) and a `SupportedParameters` list derived from them (`tool_choice` only where forced tool choice is accepted, `reasoning` and `reasoning_effort` only where the model reports thinking or effort levels; `temperature`, `top_p` and `top_k` are never listed). Facts the API does not report (forced tool choice rejected on Fable 5.x, Mythos 5.x, Opus 5.5, Sonnet 5.5 and Sonnet 5.6; thinking that cannot be disabled on Fable 5.2, Opus 5.5 and Sonnet 5.6; the five effort levels of Sonnet 5.6; manual thinking budgets rejected on Claude 4.7 and later) come from a built-in rule table (`AnthropicModelRules`); a value reported by the API wins. An unknown model has every capability unknown: nothing is hidden or blocked on a guess. Retired models are dropped; deprecated models are hidden unless `IncludeDeprecatedModels` is `true` (the configured `Model` is always listed). The list is cached per credential (SHA-256 of base URL, workspace and key; the key is never stored) for `ModelCatalogCacheMinutes` (default 10, `0` disables); a failed refresh keeps the stale entry for one more TTL and is not retried for one minute. Request shaping reads only the cached list and the rule table and never triggers a list call.
- A module descriptor (`anthropic`, category model provider) so the provider can be configured through module administration.

### Configuration

| Parameter | Required | Description |
| --- | --- | --- |
| `ApiKey` | yes | Anthropic API key (secret). |
| `Model` | yes | Model identifier. Pre-filled with `claude-haiku-5-5`. |
| `BaseUrl` | no | Defaults to `https://api.anthropic.com`; an absolute https API base URL on a host of the operator list `Lari:Providers:Anthropic:AllowedBaseHosts` is accepted, with or without `/v1`. Pin `Modules:anthropic:BaseUrl` in host configuration to keep tenants from selecting another listed endpoint. |
| `ApiVersion` | no | Defaults to `2026-10-21`. The legacy `2023-06-01` version is available for integrations that still require sampling parameters. The console offers both and accepts another date in the `YYYY-MM-DD` format; the format is also checked on save. |
| `WorkspaceId` | no | Optional workspace selector for API keys that can access multiple workspaces. |
| `PromptCaching` | no | Prompt caching (master switch). Default `true`; `false` turns it off. A cache write costs a quarter more than regular input, a cache read a tenth of it. |
| `ThinkingBudgetTokens` | no | Legacy manual thinking budget (at least 1024, below max tokens), for Claude 4.6 and earlier only; rejected locally for models that do not accept it. Use the agent's adaptive reasoning effort for Claude 4.7 and later and Claude 5. |
| `StreamIdleTimeoutSeconds` | no | Seconds without a received line after which a stream is abandoned (default `120`, `0` disables). |
| `MaxRetries` | no | Retries of a transient failure, 0 to 5 (default `2`; `0` disables). See Retries. |
| `RetryBaseDelayMs` | no | Base of the full-jitter exponential backoff (default `1000`). |
| `RetryMaxDelayMs` | no | Upper bound of the backoff delay (default `30000`). |
| `MaxRetryAfterSeconds` | no | A `retry-after` above this many seconds ends the retries (default `60`). |
| `CacheTtl` | no | `5m` (default) or `1h`; applies with `PromptCaching`. |
| `CacheMode` | no | `Automatic` (default) or `Explicit`; see Prompt caching. |
| `CacheControlSupported` | no | `false` omits `cache_control` for gateways that reject it. Default `true`. |
| `ServerSideFallback` | no | `true` asks the API to answer a refused request with another model (`fallbacks: "default"`, only on `api.anthropic.com`). Default `false`. |
| `MidConversationToolChanges` | no | `true` declares the skill tools from the first request and offers them in a system message when the skill is read, so the cached prefix and the reasoning are kept. Only on `api.anthropic.com` and models that take mid-conversation system messages. Default `false`. |
| `EagerToolInputStreaming` | no | `true` sets `eager_input_streaming` on tools with a closed schema of streamed requests; unreadable arguments reach the argument check as `INVALID_JSON` and are refused. Only on `api.anthropic.com`. Default `false`. |
| `CodeExecution` | no | The installation switch of [code execution](../runtime/code-execution.md). Data leaves the installation. Default `false`. |
| `StrictTools` | no | A tool marked `ToolDescriptor.Strict` (`[LariTool(..., Strict = true)]`) is always sent with `strict: true` when its schema qualifies; `true` here does the same for every tool. A schema qualifies when it is closed (`additionalProperties: false` and `required`, nested objects closed too), within 20 tools, 24 optional and 16 union parameters; a function opts out with `lari.tool.strict = false`. A marked tool that does not qualify is sent without it and logged once. No tool of a refused turn runs, nor of a strict turn cut by the output limit. Only on `api.anthropic.com`. Default `false`. |
| `CacheTools` | no | In explicit mode also put a breakpoint on the last tool. Default `false`. |
| `ForcedToolChoicePolicy` | no | `Fail` (default) or `Auto`: what to do when a required tool call is requested on a model that rejects forced tool choice. |
| `MaxOutputTokens` | no | Output ceiling when the caller sets none. Default `0`: the largest output the model allows (its model list reports it; 32,000 when it does not). Keep an explicit value at 1024 or more on Claude 5 because thinking tokens count against it. |
| `DefaultEffort` | no | `low`, `medium`, `high`, `xhigh` or `max`, sent as `output_config.effort` when the agent sets no reasoning and the model lists the level. Empty (default) keeps the API default. |
| `ExactTokenCounting` | no | `true` counts the conversation with `count_tokens` before the runtime decides to summarize or compact it. Default `false`; see Token counting. |
| `CodeExecutionContainerCostUsd` | no | Estimated cost of one [code execution](../runtime/code-execution.md) container, added to the call that starts it. Default `0` (not counted). |
| `IncludeDeprecatedModels` | no | `true` lists models the API marks as deprecated (with their dates). Default `false`; the configured `Model` is always listed. |
| `ModelCatalogCacheMinutes` | no | Minutes the model list is cached per credential. Default `10`; `0` disables the cache. |

### Token counting

`AnthropicTokenCounter` is an `ITokenCounter` over `POST /v1/messages/count_tokens`. `CountTokensAsync` asks the endpoint and caches the
answer; the synchronous `CountTokens` never calls the network: it uses the cached count of the longest prefix of the list and estimates the
rest with the fallback counter. When the endpoint refuses or cannot be reached (it rejects server tools, MCP servers and images or
documents given by URL), the fallback answers, so the characters-per-token estimate stays the offline default. The endpoint is free and
has its own rate limit; its result is itself an estimate that can differ slightly from the billed input.

With the `ExactTokenCounting` parameter the runtime uses this counter when it loads a history and for the first compaction decision of a
run. Later decisions inside the run and the cost estimate before a run keep the local estimate.

The counter is an `IAsyncTokenCounter`, the optional interface over the unchanged synchronous `ITokenCounter`. It is turned on by
the `ExactTokenCounting` parameter and not by a service registration, because a provider client is built per tenant from its module
parameters. Images and documents given by URL are left out of the counted request and added by the local estimate. The cost
estimate before a run (`AgentPreflightEstimator`) has no conversation and no provider client, so it stays local.

### Tests

The Anthropic tests run offline. Their request and response bodies are fixtures under `Lari/Lari.AI.Providers.Anthropic.Tests/Fixtures/` (`messages.*.json`, `stream.*.sse`, `error.*.json`, `models.page*.json`), written from the documented shapes of the Anthropic reference with the source of each listed in `Fixtures/SOURCES.txt`, and loaded through `FixtureFile` of `Lari.AI.Testing.Http`. The opt-in live suite is in `Live/` and is described under [Live tests](#live-tests). `ProviderUsageLedgerTests` runs a real client over a fixture stream through the runtime, the real pricing seed and the cost calculator, and checks the ledger row, the session totals, the cost and the usage text (including the Haiku 5.5 prompt tier).

### Live tests

The opt-in suite `Lari/Lari.AI.Providers.Anthropic.Tests/Live/AnthropicLiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. Its dry run uses a local fake upstream. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md).

The suite is skipped without `LARI_TEST_LIVE_ANTHROPIC=1` and the key, skipped with a message naming `LARI_TEST_LIVE_ANTHROPIC_MODEL` when that is missing (use `claude-haiku-5-5`), refuses a non-https `LARI_TEST_LIVE_ANTHROPIC_BASE_URL`, and never prints the key. It enforces its own cost cap (default 0.25 USD per run, `LARI_TEST_LIVE_ANTHROPIC_MAX_COST_USD`): before each call it adds the worst case of that call to the spend so far, priced with the adapter's pricing seed and the runtime cost calculator, and stops instead of making a call that could pass the cap. Use a dedicated workspace with a monthly spend limit of 5 USD.

Rules the suite applies:

- A scenario passes only when every assertion holds.
- A 429 or 529 fails the scenario with the `retry-after` value in the message. The suite sets `MaxRetries` to `0`, so nothing is retried within a run.
- A scenario that exceeds its time limit (60 seconds, 120 for thinking) fails, and a scenario the cost guard stopped is reported as skipped.
- The cost guard keeps the run under the cost cap, and the Lari.AI cost of the cache calls can be compared with the cost shown in the Anthropic Console for the same calls.

| Step | Scenario (suite step name) |
| --- | --- |
| 1 | `ListsModels` (`models`, free): the configured model is listed with a name, a positive context length and capability flags; which of the four current ids the account sees, deprecated entries and the real `capabilities` shape recorded |
| 2 | `AnswersAShortPrompt` (`completion`): text, positive usage, finish `Stop`, `ModelId` equal to the configured id, `msg_` response id, a price for the model |
| 3 | `StreamsAShortAnswer` (`streaming`): text deltas, one final usage after the last text, finish `Stop`; whether an empty thinking block arrives |
| 4 | `CallsATool` (`tools`): one `get_time` call, finish `ToolCalls`, replay with the result gives text |
| 4b | `ForcedToolChoiceFollowsTheModel` (`modelb`): a restricted model is rejected locally with no request; Haiku 5.5 accepts a forced mode |
| 5 | `ReportsCacheUsage` (`cache`): write on call 1 (5m split equal to the write total), read on call 2, `cache_inactive` on a short prompt; Lari.AI cost against the Console |
| 5b | `ReportsOneHourCacheUsage` (`cache1h`): the 1h write split equals the write total |
| 6 | `StreamsAndReplaysThinking` (`thinking`): positive thinking tokens, summarized text, a sealed signed block, a successful replay, local rejection of a manual budget |
| 7 | `RejectsAnUnknownModel` (`errors`, free): HTTP 404 mapped to `ModelUnavailable` with `model_not_found`, a request id, one request only |
| 8 | `RejectsABadKey` (`errors`, free): `Unauthorized`, the key absent from the message |
| 9 | Token counting | The adapter has no token-counting port, so this scenario is always skipped. |

### Unpriced models

The Models API returns no prices, so an id that is not in the seed and has no override under `Modules:anthropic:Pricing:<model>` is unpriced: its calls are recorded with `Cost = null`, never zero. The seed also lists the aliases that resolve to the dated ids of the pre-4.6 models (`claude-sonnet-4-5`, `claude-haiku-4-5`, `claude-opus-4-5`, `claude-opus-4-1`, `claude-opus-4`, `claude-sonnet-4`) with the same prices; the lookup is exact and case-insensitive, and the runtime prices by the model id of the response. `claude-mythos-preview` (limited access) is deliberately not seeded: add a price under `Modules:anthropic:Pricing` when access is granted. The runtime warns once per provider and model (`Model {model} has no price; its calls are recorded as unpriced. Add Modules:anthropic:Pricing:{model}.`), shows `Cost: unpriced` in the usage event text and counts the call in `ModelUsage.UnpricedCalls` of the session, so a session cost is a known lower bound. `Lari:Billing:UnpricedModelPolicy` (`Warn` default, `Block`) can refuse such a call when a cost budget applies; see [Billing and pricing](../core/billing-and-pricing.md#model-pricing).

### Prompt caching

`PromptCaching` (default `true` in the module configuration) is the master switch; `CacheTtl`, `CacheMode`, `CacheControlSupported` and `CacheTools` apply only when it is on. A conversation resends its history every turn, so later turns read it from the cache; a request with `ChatOptions.AdditionalProperties["lari.prompt_caching"] = false` (a one-off prompt such as the conversation summary) writes nothing. `AnthropicOptions.PromptCaching`, for code that builds the client directly, stays `false` unless set.

- **Automatic mode** (default) sends one top-level `cache_control: {type: "ephemeral"}`; with `CacheTtl = 1h` it adds `ttl: "1h"`. With the defaults the request body is exactly what it was before these options existed.
- **Explicit mode** sends `system` as a text block carrying the breakpoint (with the configured TTL), optionally also the last tool (`CacheTools`), and places a breakpoint on the last content block of every message whose `ChatMessage.AdditionalProperties["lari.anthropic.cache_breakpoint"]` is `"5m"` or `"1h"`. At most four breakpoints in total (`too_many_cache_breakpoints`), and a 1-hour breakpoint never after a 5-minute one in the order tools, system, messages (`cache_ttl_order`); both fail locally with `InvalidRequest` before any request.
- **Gateways.** `CacheControlSupported = false` omits `cache_control` entirely (Bedrock-like endpoints answer 400 to a top-level `cache_control`) and logs once.
- **Minimum length.** Below the per-model minimum the API does not fail, both cache fields are just 0. The adapter has no tokenizer: it estimates the cacheable prefix as characters / 3 and, when that is under half of the model's minimum, logs once per model per hour. After the response, caching on with no cache read and no cache write sets `lari.anthropic.cache_inactive = "below_minimum_or_changed_prefix"` (response, finish and usage updates). Minimums (`AnthropicCacheRules`; the 4.7 and later tokenizer yields about 30 percent more tokens for the same text): 512 tokens for Fable 5.x, Mythos 5.x, Opus 5, Opus 5.5, Sonnet 5.5, Sonnet 5.6 and Haiku 5.5; 1,024 for Sonnet 5, Sonnet 4.x, Opus 4, 4.1 and 4.8; 2,048 for Opus 4.7; 4,096 for Opus 4.6, Opus 4.5 and Haiku 4.5. An unknown model has no hint.
- **Invalidation.** Changing `tool_choice` between calls, adding or removing images and some thinking or effort changes invalidate the cached prefix; the runtime owns the tool mode, so this is only documented here as a cause of cache misses.
- **Pricing.** One-hour cache writes cost twice the input price (five-minute writes 1.25 times). The usage keeps the split (`cache_write_5m_input_tokens`, `cache_write_1h_input_tokens`), `ModelPricing.PricePer1MCacheWrite1h` (seeded at twice the input price, override `Modules:anthropic:Pricing:<model>:CacheWrite1h`) prices the one-hour part, and `DefaultCostCalculator` prices the rest at the five-minute rate. A model without a one-hour price is priced at the five-minute rate and logs a warning once (an under-estimate).

### Usage mapping and routing facts

`input_tokens` stays the non-cached remainder; `cache_read_input_tokens` maps to `CachedInputTokenCount` and `cache_creation_input_tokens` to `AdditionalCounts["cache_write_input_tokens"]` (with the 5m/1h split in `cache_write_5m_input_tokens` and `cache_write_1h_input_tokens`); `output_tokens_details.thinking_tokens` is a subset of the output tokens and is not added again. While streaming, the cumulative `message_delta` usage is merged over `message_start`, and the 5m/1h split of `message_start` is carried across a delta that reports only the total (it is dropped when the new total is smaller than the carried split). `usage.service_tier`, `usage.inference_geo` and `usage.speed` are exposed as the strings `lari.anthropic.service_tier`, `lari.anthropic.inference_geo` and `lari.anthropic.speed` on the response (or the finish and usage updates) and on the `UsageContent` properties, only when the API reports them. The documented price is 1.1 times on all token prices when `inference_geo` is not global; Lari.AI has no such multiplier yet, so the cost can be about 10 percent low for those calls and the adapter logs an Information line when the geo is not `global` (the live run compares the Console cost to confirm it before a multiplier is added). The runtime counts cache tokens in per-conversation token budgets and shows them in the usage text (`Input | Output | Cache read | Cache write | Thinking`); see [Billing and pricing](../core/billing-and-pricing.md#usage-analytics).

### Streaming, partial usage and stop handling

- **Partial usage.** The input and cache tokens of `message_start` are billed by Anthropic whether or not a stream finishes. When a stream ends with an `error` event, a truncated stream, an idle timeout or a cancellation, the adapter yields one final update with `UsageContent` (and `lari.usage.partial = true` on the update and the content) and then rethrows the original exception, so a consumer that is still enumerating (the runtime is) records it. Output tokens are those of the last `message_delta` (or `message_start`); text generated after it is not counted, so the partial cost is a lower bound. A consumer that stops enumerating without a token (`break`, dispose) cannot receive it. The runtime writes the failed or cancelled call's ledger row with `IsPartial = true`, the session totals include it, and the usage event text ends with `Partial (lower bound)`.
- **Idle timeout.** `StreamIdleTimeoutSeconds` (default `120`, `0` disables): no received line for that long (ping events and comments count) ends the stream with `LariException(ModelUnavailable)`, error code `stream_idle_timeout`, after the partial usage. The 10-minute HTTP client timeout covers only the time to the response headers.
- **Unknown content blocks** (for example a `fallback` block or a future type) are skipped in both the non-streaming and the streaming path, with one warning per type and the response property `lari.anthropic.skipped_blocks` (comma-separated types); `thinking`, `redacted_thinking`, `text` and `tool_use` stay supported. `ping` and unknown events are ignored as the streaming documentation requires.
- **Truncated tool calls.** A `tool_use` block cut off by `stop_reason` `max_tokens` or `model_context_window_exceeded` produces no `FunctionCallContent`; the turn ends with `FinishReason = Length` and `lari.anthropic.truncated_tool_call = "<tool name>"`. A complete block with invalid JSON under another stop reason stays a `ProviderError`.
- **Schema enforcement failures and structured answers.** A turn that stops with `schema_enforcement_failed` never runs a tool call: its calls are removed (a stream also discards unfinished blocks instead of failing) and `lari.anthropic.schema_enforcement_failed = true` is set. In a non-streaming call with a JSON Schema response format that ends with `end_turn`, only the last non-empty text block is kept. A `nullable` flag in the response schema is sent as an `anyOf` with a `null` branch.
- **Refusals and pauses.** `refusal` maps to `ContentFilter`; the category of `stop_details` (control characters removed, 200 characters at most) is copied to `lari.anthropic.stop_details`. `pause_turn` (only emitted with server tools, which the adapter never sends) stays the custom finish reason `pause_turn`.

### Retries

The adapter retries transient failures itself, inside the request (not through a generic resilience handler, because the decision needs the parsed error body). `MaxRetries` (default `2`, range 0 to 5, `0` disables), `RetryBaseDelayMs` (`1000`), `RetryMaxDelayMs` (`30000`) and `MaxRetryAfterSeconds` (`60`) are module parameters. Retried: HTTP 500, 502, 503, 504, 408, 529 and 429 rate limits (and, while streaming, an `overloaded_error`, `api_error`, `timeout_error` or `rate_limit_error` event), plus connection failures and a timeout of a single attempt that is not the caller's cancellation. Never retried: 400, 401, 402, 403, 404, 413, 422, redirects, the spend-cap 429 (`enforced_spend_limit_reached`) and any `ProviderQuotaExceeded`. The wait is the `retry-after` header when present (a value above `MaxRetryAfterSeconds` ends the retries and the exception keeps `RetryAfter`), otherwise full-jitter exponential backoff `random(0, min(RetryMaxDelayMs, RetryBaseDelayMs * 2^attempt))`; cancelling during the wait throws `OperationCanceledException` immediately. A request is rebuilt for every attempt. A stream is restarted only while nothing has been yielded to the caller (an HTTP error before the stream starts, or an `error` event before any content): once the first update was delivered an error ends the stream with the mapped exception and is never replayed. The total of HTTP and stream-start retries is bounded by `MaxRetries`. A retry after a failure that happened after the model produced output can be billed twice; the policy accepts that because it only retries failures that precede output and 5xx/529 answers. Every retry logs at Information `Anthropic request retry {Attempt}/{Max} after {Reason} in {DelayMs} ms (request id ...)` and the response (or the finish and usage updates of a stream) carries `lari.anthropic.retry_count` when at least one retry happened. The live suite pins `MaxRetries` to `0` through `LARI_TEST_LIVE_ANTHROPIC_MAX_RETRIES` so the first run shows raw behavior.

### Errors

The adapter reads at most 16 KiB of an error body, parses the documented `{type: "error", error: {type, message, details?: {error_code}}, request_id}` shape leniently and captures the `request-id` header (the body `request_id` is the fallback). The exception message never contains the body, the prompt or the key: it reads `Anthropic API returned HTTP {status} ({error_type}), request id {request_id}.` with the optional parts omitted. Only for a rejected request (400/422 `invalid_request_error`) it appends ` Anthropic said: {message}` (sanitized, 300 characters at most, `sk-ant-` keys masked), because that text names the offending field. Replayed assistant turns send their signed thinking blocks first (the runtime stores text, reasoning, tool calls), several concatenated thinking envelopes are all replayed, and whitespace-only text blocks are dropped. Sanitized values travel in `Exception.Data`: `anthropic.http_status`, `anthropic.request_id` (only when it matches `^req_[A-Za-z0-9_-]{4,64}$`), `anthropic.error_type` and `anthropic.error_code` (`[a-z_]{1,64}`) and `anthropic.error_message` (control characters removed, 300 characters at most; untrusted text). Mid-stream `error` events use the same mapping. `LariErrorCategory.ProviderQuotaExceeded` is new and not retryable.

| HTTP status | Type or code | Category | Retryable |
| --- | --- | --- | --- |
| 429 | code `enforced_spend_limit_reached` | `ProviderQuotaExceeded` | no |
| 429 | other (`rate_limit_error`) | `RateLimited`, `RetryAfter` from `retry-after` | yes |
| 400 | `invalid_request_error` whose message mentions a spend or usage limit (wording unverified) | `ProviderQuotaExceeded` | no |
| 400, 422 | other | `InvalidRequest` | no |
| 400 | message mentions `tool_choice` and "not supported" | `InvalidRequest`, `anthropic.error_code = forced_tool_choice_unsupported` | no |
| 400 | message mentions `thinking` and "not supported" | `InvalidRequest`, `anthropic.error_code = thinking_type_unsupported` | no |
| 401, 403 | `authentication_error`, `permission_error` | `Unauthorized` | no |
| 402 | `billing_error` | `ProviderQuotaExceeded` | no |
| 404 | `not_found_error` | `ModelUnavailable`, `anthropic.error_code = model_not_found` | no (`IsRetryable` is false: the id does not become valid by asking again); the message names the requested model |
| 413 | `request_too_large` | `ContextLimitExceeded` | no |
| 500 | `api_error` | `ModelUnavailable` | yes |
| 504, 408 | `timeout_error` | `ModelUnavailable` | yes |
| 502, 503 | any | `ModelUnavailable` | yes |
| 529 | `overloaded_error` | `ModelUnavailable` | yes |
| other | any | `ProviderError` | no |

### DI Registration

```csharp
services.AddAnthropic();
```

`AddAnthropic` registers a named `IHttpClientFactory` client, the chat-client factory, the pricing provider and the module descriptor. The key is read from module configuration or the secret store, never from a checked-in file.

`MaxOutputTokens` (default 0: the model's own maximum output) is a module parameter; a per-call `ChatOptions.MaxOutputTokens` wins, and an invalid value falls back to 0 with a warning. Thinking is on by default on every Claude 5 model and its tokens count against `max_tokens`, so a small ceiling (below 1024) can end a turn with only a thinking block: the adapter logs a warning once per model in that case and, when a response stops at `max_tokens` with thinking and no text or tool call, keeps `FinishReason = Length` and sets the response property `lari.anthropic.truncated_by_thinking = true` (non-streaming response and streaming finish and usage updates alike). Request shaping uses the model capabilities (cached model list, then the rule table; an unknown model is sent as asked and the API answers):

- `ChatOptions.Reasoning` with an effort sends `thinking: {type: "adaptive"}` and `output_config.effort`; an effort the model does not list is clamped to the nearest lower listed level and reported as `lari.anthropic.effort_adjusted = "<from>-><to>"`.
- `ReasoningEffort.None` sends `thinking: {type: "disabled"}` where the model accepts it (or when that is unknown); on models that cannot disable thinking (Fable 5.2, Opus 5.5, Sonnet 5.6, from the rule table when the model list does not say) no `thinking` field is sent, `lari.anthropic.thinking_disabled_unsupported = true` is set, and when the model lists effort levels the lowest one is sent as `output_config.effort` (`lari.anthropic.thinking_disabled_effort_lowered`).
- `DefaultEffort` (module parameter, empty by default) sets `output_config.effort` when the caller sets no reasoning and the model lists that level.
- `ThinkingBudgetTokens` (manual budget, `thinking.type = enabled`) is for Claude 4.6 and earlier only; on a model whose capabilities say it is rejected (Claude 4.7 and later, every Claude 5 model) the request fails locally with `InvalidRequest`, error code `thinking_budget_unsupported` (`Exception.Data["anthropic.error_code"]`), and nothing is sent.
- Sampling parameters that cannot be sent are dropped and noted on the response (see below).

**Tool choice.** A required tool call (`RequiredChatToolMode`, any tool or one named function) maps to `tool_choice` `any` or `tool`, which the API rejects with a 400 on Fable 5.x, Mythos 5.x, Opus 5.5, Sonnet 5.5 and Sonnet 5.6. For models the capabilities (rule table) mark as rejecting it, `ForcedToolChoicePolicy` decides: `Fail` (default) throws `InvalidRequest` with code `forced_tool_choice_unsupported` before any request; `Auto` sends `{type: "auto"}`, logs a warning once per model and sets `lari.anthropic.tool_choice_downgraded = "required->auto"`. For an unknown model the forced value is sent as asked. `ChatOptions.AllowMultipleToolCalls = false` sets `disable_parallel_tool_use`; tool definitions without a description omit the field; a failed tool result without text carries the exception message (500 characters at most) with `is_error`. Switching `tool_choice` between calls invalidates the cached tools and system prefix of prompt caching.

`ChatOptions.Reasoning` selects adaptive thinking and effort; `ReasoningOutput.Full` is represented as a summary because the API does not expose raw full reasoning. `temperature`, `top_p` and `top_k` never fail a request: they are left out when thinking is configured, when the model does not take them (every Claude 5 model, Opus 4.7 and 4.8) or with the default API version, and the response carries `lari.anthropic.sampling_dropped` with the reason (a warning is logged once per model). Saving an agent that sets one of them says so in `warnings`. Configure the legacy API version only when an integration still needs those parameters on an older model. Pricing is configured under `Modules:anthropic:Pricing` (see [CLI agents](../runtime/cli-agents.md#pricing-and-cache)).

The same provider is also the connection type used by [Claude Code agents](../runtime/cli-agents.md), which run the Claude Code CLI with an Anthropic key instead of the Lari.AI model loop. Official references: [API versions](https://platform.claude.com/docs/en/api/versioning), [Messages API](https://platform.claude.com/docs/en/api/http/messages), [extended thinking](https://platform.claude.com/docs/en/build-with-claude/extended-thinking), [thinking](https://platform.claude.com/docs/en/build-with-claude/thinking), [prompt caching](https://platform.claude.com/docs/en/build-with-claude/prompt-caching), [streaming](https://platform.claude.com/docs/en/build-with-claude/streaming), and [vision](https://platform.claude.com/docs/en/build-with-claude/vision).

## Provider settings per agent

A chat provider is configured in three layers, lowest to highest:

1. **Provider default.** The `DefaultValue` the module descriptor declares for a parameter.
2. **Tenant module configuration.** What the tenant saved in the module's Configure dialog, with host configuration (`Modules:{module}:{Parameter}`, environment variables) above it. A value the host pins cannot be changed by a tenant or an agent.
3. **Agent override.** `AgentDefinition.ProviderOptions`, set in the agent editor under "Provider settings for this agent". It applies to runs of that agent only and wins over layers 1 and 2.

`TenantAwareChatClientProvider` resolves layers 1 and 2 as before, merges the agent's overrides over them and only then calls the provider's chat client factory, so the factory's own endpoint and host policies still judge the merged configuration. The client cache is keyed by tenant, module and a hash of the effective module configuration (host, tenant and default values with the agent's applied overrides), evaluated before the lookup: agents whose options come to the same configuration share a client however they spell them (`True` and `true`, `promptcaching` and `PromptCaching`, ignored junk keys), two agents with different effective settings never do, and a rotated key or a changed ceiling reaches the next call because it changes the hash. The ignored-option warnings are computed per call. Each tenant keeps at most 256 clients, least recently used first, and an evicted client that is `IDisposable` is disposed (a Bedrock client holds two AWS SDK clients). The option set is validated against the provider the agent stores: a run that uses another provider (a caller override, a delegated child inheriting its parent's provider) does not apply it. The embedding and media providers have no per-agent layer.

**What is overridable.** Only a parameter whose descriptor sets `AgentOverridable = true` and declares a `Type`. The flag defaults to `false`; a module opts in the model-behavior parameters (caching, thinking budget, effort, output ceiling, retries, timeout). A secret, a read-only parameter and a `Url` parameter are never overridable whatever the flag says, so a credential, an endpoint or a base URL cannot be set per agent. Values are checked with the module's typed rules on save and again at run time. A numeric parameter with `AgentOverrideCeiling = true` can only be lowered below a value an operator set (host configuration or a tenant value): a save above it is refused and a run clamps to it, so an agent cannot widen a limit the operator set. The declared default is not a limit; the descriptor's own `Max` bounds every value. A parameter the host pins cannot be overridden at all.

**Per model.** An option key may name the model it applies to, written `Parameter|model-id` (for example `PromptCaching|claude-opus-4` or `ThinkingBudgetTokens|anthropic.claude-3-7-sonnet-20250219-v1:0`). A key without a model applies to every model of the provider, which is how options were always stored, so existing agents keep working unchanged. At run time the options are narrowed to the model the run uses (the agent's model, or the model a caller overrides it with, matched without regard to case): keys without a model first, then the keys scoped to that model over them; keys scoped to another model are left out, so the client cache still separates runs only by the values they apply. A scoped key is checked on save and at run time exactly like its parameter (type, range, choices, host pin, ceiling), and the model id may be up to 160 characters.

Marked today: Anthropic `PromptCaching`, `CacheTtl`, `CacheMode`, `CacheTools`, `ThinkingBudgetTokens`, `DefaultEffort`, `ForcedToolChoicePolicy` and `MaxRetries` (ceiling); OpenRouter `TimeoutSeconds` (ceiling); Amazon Bedrock `PromptCaching`, `CacheTtl`, `CacheTools`, `CacheConversation`, `DefaultEffort`, `InterleavedThinking`, `ForcedToolChoicePolicy`, `ServiceTier` and `MaxRetries` (ceiling); Google Gemini `DefaultThinkingLevel`, `ChatTimeoutSeconds` (ceiling) and `MaxRetries` (ceiling); Google Vertex AI `DefaultThinkingLevel`; Pollinations `TextTimeoutSeconds` (ceiling) and `MaxRetries` (ceiling). Region and endpoint overrides are deliberately not overridable (data residency and endpoint policy), nor is any key. A provider module that wants to be tunable per agent marks its own parameters; the agent editor and `GET /api/admin/agent-providers/{name}/options` pick them up without any other change. The sampling parameters (temperature, top P, top K, max tokens) and reasoning effort and output are agent fields of their own and are not part of this map; the module `MaxOutputTokens` is only the fallback when a call sets none, which an agent run never does, so it is not offered per agent.

## Media generation

Generation usage is recorded by the caller of a client; see "Generation usage and cost" below. Image, video, speech, voice design and talking avatar clients are resolved per tenant through `IImageGenerationClientProvider`, `IVideoGenerationClientProvider`, `ISpeechSynthesisClientProvider`, `IVoiceDesignClientProvider` and `ITalkingAvatarGenerationClientProvider`. The provider checks that the module is enabled for the tenant, reads the module parameters (host configuration, then the tenant's stored values, then declared defaults) and asks the module's factory for a client. VoiceStudio speech synthesis and voice-profile operations are documented in the [VoiceStudio guide](voicestudio.md).

The client built for a tenant and module is cached only while its resolved parameters stay the same. The parameters are read on every call, so a rotated API key or a changed model takes effect on the next call without restarting the host. A replaced client is not disposed, because a call may still be using it.

### OpenAI image generation (`openai-media`)

`AddOpenAIMediaGeneration()` registers the tenant-aware image client. Its module parameters are `ApiKey` (required secret), `BaseUrl` (default `https://api.openai.com/v1`, https only), `AllowedBaseHosts` (default `api.openai.com`), `ImageModel` (default `gpt-image-2.6-flare`) and `TimeoutSeconds` (default `180`). The factory reads these from the resolved module configuration (host pin, then tenant value, then default). When that configuration has no `ApiKey`, the factory falls back to the host options key, which is `Modules:openai-media:ApiKey` and then `OPENAI_API_KEY`, so the legacy variable works for tenant clients too; a tenant key wins over it, and the resolver's environment alias for a pin is `OPENAI_MEDIA_API_KEY`.

**Endpoint and timeout policy.** The base URL must be an https URL on a host the operator lists in `Lari:Providers:OpenAIImage:AllowedBaseHosts` (default `api.openai.com`; an exact name or a subdomain; an IP literal or `localhost` only by exact entry), checked by `ProviderEndpointPolicy` before any request. The tenant `AllowedBaseHosts` can only narrow that list. A rejected URL throws `ArgumentException` naming the host, never the key. The named client `lari-openai-media` never follows a redirect (a 3xx answer is a failure) and has no `HttpClient` timeout: the client applies the call deadline itself, `TimeoutSeconds` (tenant value, else the host value, else 180), capped by the host ceiling `Lari:Providers:OpenAIImage:MaxTimeoutSeconds` (default 600). A call that exceeds the deadline throws `TimeoutException`; the outcome is unknown, so the image may still have been generated and billed. **Breaking:** a tenant that points `openai-media` at a gateway needs the operator to list its host, and an `http` base URL is no longer accepted.

With no references, the client sends `POST {BaseUrl}/images/generations`; with references it sends `POST {BaseUrl}/images/edits`, requiring every reference to already be materialized and sending at most the first 16. The request asks for base64 JSON output (`b64_json`), clamps image count to 1–4 and maps `16:9`, `9:16` and `1:1` to the configured pixel sizes; other or missing ratios are sent as `auto`. The response body is read as text and the images are decoded from base64. Provider usage, when present, is call-level data repeated on each returned image, so callers must not sum it across images.

These details were source-inspected; no live OpenAI image request was made.

Every image, video, talking-avatar and speech result has an optional `Usage` member of type `GenerationUsage`; a null member means the provider did not report that figure. OpenAI and Pollinations report the usage of the whole call and repeat it on each image of the result, so a caller must not sum it across images. ElevenLabs reports characters and HeyGen reports duration; the OpenAI-compatible speech endpoint reports none. The caller still records the usage, as described below.

### Safe media downloads

`Lari.AI.Core.Generation.Download` holds the public `SafeMediaDownloader`, `SafeMediaDownloadPolicy`, `MediaKind` and `DownloadedMedia`. The policy sets the allowed hosts, whether and how far redirects are followed, the maximum size and the expected media kind; the downloader refuses a host outside the allowlist (including after a redirect), an over-size body (declared or counted while streaming) and content whose signature does not match the kind. The Fal, HeyGen, Runway and Google Gemini video clients download through it, and a custom provider can use it the same way. `DownloadedMedia.ContentType` is decided by what was validated, never by the response header: `video/mp4`, `image/png`, `image/jpeg` or `image/webp` by signature, and `application/x-subrip` for a subtitle, which must be strict UTF-8 SRT text (an index line followed by a time line, no control characters).

**Destination guard.** `SafeMediaHttpHandler.Create()` returns the primary handler these clients use: redirects are never followed automatically, and every connection resolves the host name itself and refuses a loopback, private, link-local, carrier-grade NAT (`100.64.0.0/10`, which holds `100.100.100.200`), reserved, multicast or metadata destination, including an IPv6 literal that embeds such an IPv4 address (IPv4-mapped, NAT64, 6to4, Teredo, ISATAP). A name that resolves to a mix of public and private answers is refused as a whole, which also defeats a rebinding name that was public when the allowlist was checked. Behind a private egress proxy the guard sees the proxy address; set `Lari:Providers:Fal:AllowPrivateDestinations`, `Lari:Providers:HeyGen:AllowPrivateDestinations`, `Lari:Providers:Runway:AllowPrivateDestinations` or `Lari:Providers:GoogleGemini:AllowPrivateDestinations` to `true` and enforce the destination policy at the proxy.

**Host-owned download hosts.** The download host allowlist of Fal, HeyGen and Runway is host policy: `Lari:Providers:Fal:DownloadHostAllowlist`, `Lari:Providers:HeyGen:DownloadHostAllowlist` and `Lari:Providers:Runway:DownloadHostAllowlist` (comma-separated or indexed children; the defaults are `fal.media`, `heygen.ai` and `runwayml.com` plus `dnznrvs05pmza.cloudfront.net`). The tenant parameter `DownloadHostAllowlist` can only narrow that list (an entry that is a listed host or one of its subdomains); entries outside it are dropped, and a tenant that names only such entries gets an empty list, so every download is refused. A tenant that needs an additional host must ask the operator to list it. Gemini has a separate `Lari:Providers:GoogleGemini:AllowedDownloadHosts` host policy; tenant values can only narrow the operator list. Runway's `GenerationJobHandle.ProviderRequestId` is the Runway task id.

### Runway (`Lari.AI.Providers.Runway`)

The Runway client (module `runway-media`) generates video from text or from a start image. The API base URL (a tenant value) must be an https URL on a host the operator lists in `Lari:Providers:Runway:AllowedBaseHosts` (default `api.dev.runwayml.com`; checked by `ProviderEndpointPolicy` in the factory before a client is built, in addition to the destination guard below); the named client `lari-runway-media` never follows a redirect (a 3xx answer is a failure) and a rejected URL throws `ArgumentException` naming the host, never the key. **Breaking:** a tenant that uses a private gateway needs the operator to list its host. Its output is downloaded through the shared safe downloader: https only, an allowlisted host, no IP literal, at most one checked redirect, a size cap and an MP4 signature check; a response that is not an MP4 is refused, and the HTTP client does not follow redirects by itself. The `TimeoutSeconds` parameter bounds one call (task creation, polling and download); the named `HttpClient` has no timeout of its own.

Asynchronous use: the client also implements `IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>` and the same interface for `VideoImageGenerationRequest`. `SubmitAsync` returns a `GenerationJobHandle` whose `ProviderRequestId` is the Runway task id, so a caller can store the handle, and after a restart any client instance can call `GetStatusAsync` (one GET) and `GetResultAsync` (one GET plus the download from an allowlisted host, without the API key) without submitting again. Runway has no documented idempotency header, so the idempotency key is ignored. The `ProviderData` of the handle holds the duration that was sent to Runway.

Duration and ratio: Runway renders 2 to 10 seconds, so the client sends `Math.Clamp(DurationSeconds, 2, 10)` and reports that same number in `GeneratedVideo.DurationSeconds` and in the handle, so billing follows the video that was generated. The supported aspect ratios are `16:9` (1280:720) and `9:16` (720:1280); a missing ratio is landscape and any other value throws `ArgumentException` before a request is sent (the Runway-native `1280:720` and `720:1280` are accepted as well). The list was not re-checked against the current Runway reference for each model; if a model accepts more ratios, add them to the client rather than mapping them silently.

### Live tests (Runway)

The opt-in suite `Lari/Lari.AI.Providers.Runway.Tests/Live/RunwayLiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. Its dry run uses a local fake upstream. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md#runway-suite).

| Step | Scenario |
| --- | --- |
| 1 | `SubmitsAJobAndReadsItsStatus`: a non-empty task id and a status that maps to a defined state; the job is not cancelled |
| 2 | `WaitsForTheRenderAndDownloadsIt`: the render completes within the time limit and the video downloads from an allowed host (opt-in, `WAIT=1`) |
| 3 | `RejectsABadKey`: HTTP 401, the key absent from the message |

### Google media models (`Lari.AI.Providers.Google`, module `google-media`)

The module calls Vertex AI (`aiplatform.googleapis.com`) with the application's default credentials. It ships **no model defaults**: Vertex model ids are retired or promoted over time and a preview id can disappear, so the module never points to one on its own. Set the ids you have verified for your project:

| Parameter | Used for |
|---|---|
| `ImagenModel` | Text-to-image. |
| `ImagenEditModel` | Image edits and generation with reference images. |
| `VideoModel` | Veo video generation, including `SubmitAsync`. |

A call whose model id is empty throws `GoogleMediaConfigurationException` with `Code` `google_media_model_not_configured` and the missing parameter in `ParameterName`, before any request or token fetch, so nothing is billed and a retry cannot help until the parameter is set. An id that is set is sent exactly as given, including a preview id: choosing one is an explicit opt-in. The same keys are read from host configuration (`Modules:google-media:ImagenModel`, `ImagenEditModel`, `VideoModel`) and from the tenant's module values. `BaseUrl` also resolves from the tenant module by default, and the adapter sends an ADC bearer token to that URL, so it must be an https URL on a host the operator lists in `Lari:Providers:GoogleMedia:AllowedBaseHosts` (default `googleapis.com`, which by the subdomain rule covers `aiplatform.googleapis.com` and `{region}-aiplatform.googleapis.com`). The check runs in the Imagen and Veo factories before any token is requested, a rejected URL throws `ArgumentException` naming the host, and the named client `lari-google-media` never follows a redirect. **Breaking:** a tenant that uses private service connect or another non-Google endpoint needs the operator to list its host.

The Gemini API (a different endpoint and an API key instead of Application Default Credentials) is not covered by this module; it has its own package and modules, `google-gemini` (chat and embeddings) and `google-gemini-media` (image and video), described next and in the [Gemini guide](gemini.md).

### Google Veo (`Lari.AI.Providers.Google`)

`GoogleVeoGenerationClient` also implements `IAsyncGenerationClient<VideoGenerationRequest, VideoGenerationResult>`. The long-running operation name is the `ProviderRequestId` of the handle and the `ProviderData` holds the video duration that was requested from the model. After a restart any client instance can check the operation (`GetStatusAsync`, one GET; an operation that finished with an error is `Failed` with the bounded error text) and fetch the video (`GetResultAsync`) without submitting again. Veo has no idempotency key, so the one passed to `SubmitAsync` is ignored.

Downloads: when a finished operation points to a Cloud Storage object (`gcsUri`), the client downloads it from `storage.googleapis.com` with the Google access token and refuses an output larger than `MaxDownloadBytes` (module parameter, default 512 MB): a declared length over the cap fails before the body is read, and an undeclared length is counted while streaming. The error is an `InvalidDataException` that mentions the maximum download size. The video stays a `byte[]` from the response to `GeneratedVideo.Content`; inline base64 is decoded once. The `gs://` URI is not logged.

Accepted requests: the client changes nothing silently and throws `ArgumentException` before any request when a request has more than 3 reference images, a duration other than 4, 6 or 8 seconds, a duration other than 8 with reference images, or an aspect ratio other than `16:9` or `9:16` (no ratio means `16:9`). The same validation applies to `SubmitAsync`. The requested resolution is the module parameter `VideoResolution` (`720p` by default, `1080p` or `4k` on request). A failure of the provider (a non-success HTTP answer from Imagen, Veo or Cloud Storage, or an operation that finished with an error) is a `LariException`: 401 and 403 `Unauthorized`, 429 `RateLimited`, 408, 502, 503 and 504 `ModelUnavailable`, 400, 404 and 422 `InvalidRequest`, anything else `ProviderError`, with the bounded provider text in the message. `GetResultAsync` on an operation that is not finished is an `InvalidRequest` `LariException`. A Veo operation still running when `MaxPollAttempts` polls are used up is a `ModelUnavailable` `LariException` (the same category as a 408 or 5xx), not a `TimeoutException`; the operation may still finish on the provider side. These limits differ between Veo versions and were not re-checked against the reference for every `VideoModel`.

### Google Gemini API (`Lari.AI.Providers.GoogleGemini`)

Chat, tool calling, structured output, thinking and embeddings for the module `google-gemini`, through the Gemini API with an API key from Google AI Studio (credits work); the guide explains when to use it instead of Vertex AI, the tenant setup, the parameters and the free-tier data-use warning: [Gemini guide](gemini.md#chat-and-embeddings-module-google-gemini). Its opt-in live suite is described in the [runbook](../operations/live-provider-tests.md#gemini-api-chat-suite).

#### Google Gemini media

Image generation and editing (Nano Banana) and video generation (Gemini Omni) for the module `google-gemini-media`, through the Gemini API with the API key of a paid-plan project; see the [Gemini guide](gemini.md). It is a separate package from the Vertex one above: it has no Google Cloud SDK dependency and the key is a tenant secret. The host policy under `Lari:Providers:GoogleGemini` sets the ceilings (image size `2K`, video `720p` and 10 seconds unless raised on purpose), the allowed base and download hosts, and whether interactions may be stored; a tenant can only lower a ceiling or narrow a list. The service stores nothing by default (`store=false`) and a safety refusal is the permanent `safety_blocked` code. `GeneratedVideo.HasAudioTrack` (optional) tells whether the returned file has an audio track, and `GenerationUsage.ThinkingTokens` (optional) carries billed reasoning tokens. The guide lists the wire details that follow the provider documentation and are checked by the opt-in live suite.

### Live tests (Gemini)

The opt-in suite `Lari/Lari.AI.Providers.GoogleGemini.Tests/Live/GeminiLiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. It has no dry run. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md#gemini-suite).

| Step | Scenario |
| --- | --- |
| 1 | `GeneratesAnImage`: one image with a content type, a request id and usage (about 0.04 USD) |
| 2 | `GeneratesAShortVideoAndReportsItsAudioTrack`: a non-empty `video/mp4` and a reported audio track flag (about 0.07 USD, needs a raised cap) |

### ElevenLabs (`Lari.AI.Providers.ElevenLabs`)

Speech synthesis and voice design for the module `elevenlabs-media`; see the [ElevenLabs guide](elevenlabs.md). The base URL must be an https URL on a host in the operator list `Lari:Providers:ElevenLabs:AllowedBaseHosts` (default `elevenlabs.io`); a tenant `AllowedBaseHosts` can only narrow it, and the named client never follows a redirect. **Breaking:** a tenant that used its own `AllowedBaseHosts` to reach a gateway needs the operator to list that host.

### Live tests (ElevenLabs)

The opt-in suite `Lari/Lari.AI.Providers.ElevenLabs.Tests/Live/ElevenLabsLiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. It has no dry run. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md#elevenlabs-suite).

| Step | Scenario |
| --- | --- |
| 1 | `SynthesizesAShortPhrase`: at least 1,024 bytes of `audio/*` from the provider `elevenlabs` |

### OpenAI-compatible speech (`Lari.AI.Providers.OpenAI`)

Text-to-speech for the module `openai-speech`, registered with `services.AddOpenAISpeech()`. The client calls `POST {BaseUrl}/audio/speech` with the key as a bearer token and returns the audio bytes in `SpeechSynthesisResult.Content` (`StorageKey` is empty). It works with the OpenAI API and with servers that implement the same route.

| Parameter | Default | Meaning |
|---|---|---|
| `ApiKey` (secret, required) | none | Bearer key. It is only sent as a header and is removed from every error message. |
| `BaseUrl` | `https://api.openai.com/v1` | Must be an absolute `https` URL. |
| `AllowedBaseHosts` | `api.openai.com` | Comma-separated hosts (exact name or subdomain) the base URL may use. The list is host policy (`Lari:Providers:OpenAISpeech:AllowedBaseHosts`); this tenant value can only narrow it. Pointing the module at another compatible server means the operator lists its host on purpose. An IP literal (any, including private and loopback ones), `localhost` or a `*.localhost` name is accepted only when the operator lists it by its exact name; a suffix entry never covers them. A tenant cannot add a host. |
| `Model` | `gpt-4o-mini-tts` | Used when the request has no `ModelId`. |
| `DefaultVoiceId` | `alloy` | Used when the request has no `VoiceProfileId`. |
| `ResponseFormat` | `mp3` | `mp3`, `opus`, `aac`, `flac`, `wav` or `pcm`; the request `OutputFormat` overrides it. Any other value throws `ArgumentException` before a request. |
| `Speed` | server default | 0.25 to 4. A request `Settings["speed"]` overrides it. |
| `Instructions` | none | Style instructions for models that accept them. A request `Settings["instructions"]` overrides it. |
| `MaxTextCharacters` | `4096` | Longer text throws `ArgumentException` before a request. |
| `TimeoutSeconds` | `120` | Deadline of the whole call, every retry and every wait included; the named `HttpClient` has no timeout of its own. |
| `MaxRetries`, `RetryBaseDelaySeconds` | `2`, `2` | Retries after a rate limit or a server error, after `Retry-After` or an exponential delay. |
| `MaxResponseBytes` | 25 MB | A declared or streamed body over the cap throws `InvalidDataException`. |

The ceilings of the limits are host policy under `Lari:Providers:OpenAISpeech`: `MaxResponseBytes` (default 50 MB), `MaxTimeoutSeconds` (300), `MaxRetries` (5), `MaxRetryBaseDelaySeconds` (30) and `MaxRetryAfterSeconds` (60), next to `AllowedBaseHosts`. A tenant value can only be lower. A `Retry-After` longer than `MaxRetryAfterSeconds` is capped, and a wait that would not fit in what is left of `TimeoutSeconds` ends the call with the failure of the last attempt instead of sleeping. The HTTP client never follows a redirect (a 3xx answer is a permanent failure), so the key cannot be sent to another host. `ProviderRequestId` is the `x-request-id` header only when it is at most 64 characters of letters, digits, `-`, `_`, `.` and `:`; otherwise it is null.

Errors are `OpenAISpeechException` with a `Category`, the `StatusCode`, the `RetryAfter` the server sent and `IsRetryable`. 400, 413 and 422 are `InvalidRequest`, 401 and 403 are `Unauthorized`, 404 is `NotFound`, and a 429 with the code `insufficient_quota` is `QuotaExhausted`; all of these are permanent. Other 429 answers are `RateLimited` and 5xx answers are `Unavailable`; both are retryable. A timeout, or a connection failure after the request was sent, sets `IsOutcomeUnknown` and is never retried, because the call may already have been billed. A 200 response with a JSON or text body, or an empty body, is refused as not being audio.

Usage: the endpoint reports no usage, so `SpeechSynthesisResult.Usage` is null; the caller can count the characters it sent. `LanguageCode` and `ZeroRetention` of the request are not sent, because the route has no such fields.

### OpenAI-compatible transcription (`Lari.AI.Providers.OpenAI`)

Speech-to-text for the module `openai-transcription`, registered with `services.AddOpenAITranscription()`. The client calls `POST {BaseUrl}/audio/transcriptions` as multipart form data with `response_format=verbose_json` and returns the text, the timed segments, the language and the audio duration in a `TranscriptionResult` (`TranscriptionSubtitles` turns the segments into SRT or WebVTT). A host reads it through `ITranscriptionClientProvider.GetClientAsync("openai-transcription", tenantId)`, the same tenant, enablement and secret resolution the speech provider uses. The call is paid for, so it is sent once and never retried; a timeout after the request left reports that the outcome is unknown.

| Parameter | Default | Meaning |
|---|---|---|
| `ApiKey` (secret, required) | none | Bearer key, only sent as a header. |
| `BaseUrl` | `https://api.openai.com/v1` | Absolute `https` URL. |
| `AllowedBaseHosts` | `api.openai.com` | Comma-separated hosts the base URL may use; host policy `Lari:Providers:OpenAITranscription:AllowedBaseHosts`, and this tenant value can only narrow it. |
| `Model` | `whisper-1` | Used when the request has no `ModelId`; `whisper-1` is the model that returns timed segments. |
| `TimeoutSeconds` | `300` | Deadline of the whole call. |
| `MaxAudioBytes` | 25 MiB | Larger audio throws `ArgumentException` before a request. |
| `MaxResponseBytes` | 8 MiB | A larger answer throws `InvalidDataException`. |

The ceilings are host policy under `Lari:Providers:OpenAITranscription` (`MaxAudioBytes`, `MaxResponseBytes`, `MaxTimeoutSeconds` (600) and `AllowedBaseHosts`); a tenant value can only be lower. When the host registered generation cost tracking, the provider hands the client out wrapped so each successful call is recorded under the kind `transcription`, priced on the audio seconds the provider reports (and on the tokens, for a token-priced model); a call that reports no duration is recorded as unpriced.

### Live tests (OpenAI)

The opt-in suite `Lari/Lari.AI.Providers.OpenAI.Tests/Live/OpenAILiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. Its dry run uses a local fake upstream. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md#openai-suite).

| Step | Scenario |
| --- | --- |
| 1 | `SynthesizesAShortPhrase`: non-empty audio with an `audio/*` content type |
| 2 | `GeneratesOneSmallImage`: one non-empty image with a known signature at the smallest size and lowest quality |
| 3 | `RejectsABadKey`: `Unauthorized`, the key absent from the message |

### fal (`Lari.AI.Providers.Fal`)

Image-to-video for the module `fal-media`; see the [fal guide](fal.md).

### Live tests (fal)

The opt-in suite `Lari/Lari.AI.Providers.Fal.Tests/Live/FalLiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. It has no dry run. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md#fal-suite).

| Step | Scenario |
| --- | --- |
| 1 | `SubmitsARenderAndCancelsIt`: a non-empty request id, a status that is not Failed, and the cancel accepted |

### ComfyUI (`Lari.AI.Providers.ComfyUi`)

Local image generation for the module `comfyui-media`, against a ComfyUI server that the host operator runs; see the [ComfyUI guide](comfyui.md). The server address comes from the host allowlist, only an operator-approved workflow template is sent, and some server behaviours are covered only by the opt-in live suite. The limits (template node counts, total steps and pixels, timeout, queue depth, download size and the size of the per-host concurrency semaphore) are host policy under `Lari:Providers:ComfyUi`; tenants can only lower them.

### Live tests (ComfyUI)

The opt-in suite `Lari/Lari.AI.Providers.ComfyUi.Tests/Live/ComfyUiLiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. It has no dry run. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md#comfyui-suite).

| Step | Scenario |
| --- | --- |
| 1 | `GeneratesOneSmallImage`: one image of a known type from an approved workflow template |
| 2 | `GeneratesOneImg2ImgImageFromARepositoryReference`: one PNG from a local reference image |

### HeyGen (`Lari.AI.Providers.HeyGen`)

Talking-avatar video for the module `heygen-media`; see the [HeyGen guide](heygen.md).

### Live tests (HeyGen)

The opt-in suite `Lari/Lari.AI.Providers.HeyGen.Tests/Live/HeyGenLiveContractTests.cs` calls the real service with your own credentials. It is skipped unless its switch variable is set and enforces a cost cap. It has no dry run. The steps, variables and cost cap are in [Live provider tests](../operations/live-provider-tests.md#heygen-suite).

| Step | Scenario |
| --- | --- |
| 1 | `UploadsATinyAssetAndReceivesAnAssetId`: a non-empty asset id; no render credits spent |

### MuseTalk (`Lari.AI.Providers.MuseTalk`)

Local talking-avatar generation through the `musetalk-media` module. The adapter uploads a materialized image or video reference and audio bytes to the host-configured service, returns a resumable job handle, and validates the downloaded MP4. It does not accept source URLs or script-only requests. See the [MuseTalk guide](musetalk.md) for the service contract, limits and host/tenant configuration boundary.

## Generation usage and cost

The provider clients themselves never write usage. The tenant-aware providers wrap every image, speech, video and avatar client they hand out in a cost-recording decorator, so a call made through a framework-resolved client is priced and recorded after it succeeds ([Automatic recording of generation calls](../core/billing-and-pricing.md#automatic-recording-of-generation-calls); `Lari:Billing:RecordGenerationUsage=false` turns it off). A client you construct yourself, without a provider, is not wrapped: wrap it with `GenerationCostRecording.Wrap(client, capture, tenantId)` or record it as below.

A caller that records itself does so once per successful provider call, after the result is stored. The simplest way is `IGenerationUsageRecorder.RecordAsync(kind, result.ProviderName, result.ModelId, GenerationUsageMeasures.ForImages(result), attribution)` (or `ForSpeech`, `ForVideo`, `ForAvatar`): it prices the call with the price in force (an override from the Pricing screen first, then the catalog; the provider names the clients report resolve through the catalog aliases, for example `google-veo` and `openai-speech`), and writes the rows below. A call whose model has no usable price writes no generation ledger row, is recorded as unpriced (never as free; it counts under Unpriced calls in usage analytics) and the result says why ([Media costing](../core/billing-and-pricing.md#media-costing)). A host that builds the record itself sets:

- the `GenerationUsageLineItem` (operation, provider, billed units, unit cost, total cost and currency; units are fractional, for example thousands of characters for speech or fractions of a minute for video);
- `ModelId`, and `RunId` when the call belongs to a run;
- an `IdempotencyKey` derived from its own job attempt id, so a retried job does not record its cost twice. The key is scoped to the tenant: a second record with the same tenant and key is ignored and the call still succeeds. A blank key means no key.

`BudgetService.ValidateGenerationUsageAsync` reads the ledger (`IGenerationUsageStore.SumAsync`) to decide whether a projected cost fits the tenant, user and agent budgets.

## Pricing and Cost Management

Lari.AI resolves model rates through `IPricingProvider` and `IPricingService`:

- **Per-model pricing**: `ModelPricing` holds per-million-token rates for input and output; cache-read and cache-write rates are optional and depend on the provider source.
- **Cache-aware calculation**: `DefaultCostCalculator` handles prompt cache hit/miss breakdown.
- **Budget enforcement**: `IBudgetService.ValidateAccessAsync` is called before each run. Usage is recorded via `UsageRecorded` events.

The built-in provider extensions register their matching pricing providers:

- **OpenRouter** reads the public `/models?output_modalities=all` catalog, including embedding models, cache rates, and context-length price overrides. `openrouter/free` has an explicit zero model rate.
- **Anthropic** ships a checked-in seed from its official pricing page; `Modules:anthropic:Pricing:<model>` can override input, output, cache-read, and cache-write rates. Anthropic's Models API does not return prices.
- **Z.AI** ships a checked-in seed from its official pricing page; `Modules:zai:Pricing:<model>` can override it. Its compatible `/models` endpoint does not return prices.
- **Vertex AI** merges a checked-in Google price seed (including current region and dated price changes) with the live LiteLLM catalog for additional Vertex-hosted models. The Google seed takes precedence for Google model IDs.
- **Amazon Bedrock** reads the official regional AWS price list and joins it to the Bedrock model catalog; the live LiteLLM catalog supplements unlisted IDs in `us-east-1`. Anthropic inference-profile prices are seeded from its current Bedrock price sheet with separate global, geographic, and GovCloud rates because most Anthropic Marketplace SKUs are omitted from AWS's bulk list. Nova/Titan offline seed prices remain scoped to `us-east-1`.
- **Pollinations** reads token rates from its live model catalog, including its embedding-model catalog.

Prices are USD per million tokens. Embedding billing uses the same provider catalogs and checked-in Google/AWS seeds. Z.AI's published price list currently omits its embedding endpoint, so an unconfigured Z.AI embedding model remains unpriced instead of receiving an invented rate. Catalogs that return no rate for a model also leave that model's cost unknown, never zero. Anthropic and Z.AI seed values were checked against their official pricing pages on 2026-11-23; other official seed sources and refresh rules are summarized in [token pricing sources](token-pricing.md). A bundled catalog of public list prices (chat, embedding, image, speech, transcription and video models of these providers, each with an `asOf` date and source) fills in prices when a provider table has none; see [Billing and pricing](../core/billing-and-pricing.md#bundled-price-catalog).

`PricingService` caches each provider's catalog for one hour and serves stale
data after a refresh failure when it has a previous result. Register the core
pricing service and calculator with `AddLariCorePricingServices()`:

```csharp
services.AddLariCorePricingServices();
```

## Model Listing

Providers that implement `ILariModelProvider` expose their model catalog to the admin UI:

```csharp
public interface ILariModelProvider
{
    Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(
        CancellationToken cancellationToken = default);
}
```

The admin API's `GET /api/admin/agent-providers` endpoint calls `ListModelsAsync` on each registered provider and returns the model catalog with IDs, names, descriptions, context lengths, and supported parameters.

## Other Providers

Lari.AI can work with any `IChatClient`/`IEmbeddingGenerator` implementation:

- **OpenAI**: `Microsoft.Extensions.AI.OpenAI`
- **Azure OpenAI**: `Azure.AI.OpenAI`
- **Ollama**: `OllamaSharp` (its client implements `IChatClient`; the older `Microsoft.Extensions.AI.Ollama` package is deprecated)
- **Anthropic**: use the first-party adapter above, or any community adapter implementing `Microsoft.Extensions.AI`

To register a custom provider, add the `IChatClient` to the DI container with a unique name and configure it in `IChatClientProvider`:

```csharp
services.AddKeyedTransient<IChatClient>("my-provider", (sp, key) =>
    new MyCustomChatClient(options));
```

## Testing a provider

The default provider and channel test suites use fakes and fixtures rather than real services. The `Lari.AI.Testing.Http` project (not packed, referenced only by test projects) holds the shared fake: `FakeHttpMessageHandler` records the method, URI, headers and body of every request in `Requests` and answers with the response your test builds with `HttpResponses.Json`, `HttpResponses.Bytes` or `HttpResponses.Status`. `FixtureFile` reads files copied to the `Fixtures` folder of the test output. Start a new provider test from these types instead of declaring a private `HttpMessageHandler`.

### Live contract tests

Opt-in tests call a real provider and are skipped unless explicitly configured. Live suites exist for Anthropic, OpenRouter, Z.AI, Pollinations, Vertex AI, Bedrock, Runway, OpenAI, ElevenLabs, fal, HeyGen, Google Gemini, ComfyUI and VoiceStudio (`Lari.AI.Providers.*.Tests/Live`). Their variables, dry runs and cost guards are in [Live provider tests](../operations/live-provider-tests.md), and each provider section above lists what its suite checks. The other providers, including MuseTalk, have fake-handler or unit tests only. The default tests never reach a live service; the opt-in suites do, with your own credentials. The run instructions of the five suites without a dry run (ComfyUI, HeyGen, ElevenLabs, Gemini, fal) are in the runbook, in the order of increasing cost. Set `LARI_TEST_LIVE_<PROVIDER>=1` (for example `LARI_TEST_LIVE_ELEVENLABS=1`) and `LARI_TEST_LIVE_<PROVIDER>_API_KEY`; without both the test is skipped. `LARI_TEST_LIVE_<PROVIDER>_MAX_COST_USD` (default `0.05`) caps the estimated cost of a run and `LARI_TEST_LIVE_<PROVIDER>_MAX_SECONDS` (default `60`) caps its duration. Two older providers need one extra value: `LARI_TEST_LIVE_ELEVENLABS_VOICE_ID` and `LARI_TEST_LIVE_FAL_IMAGE_URL`. The OpenRouter, Z.AI and Pollinations suites require `LARI_TEST_LIVE_<PROVIDER>_MODEL`, take an optional `_EMBED_MODEL`, enforce the cap on the sum of their declared per-scenario estimates and have a dry run (`LARI_TEST_LIVE_<PROVIDER>_DRYRUN=1`) over a local fake on an `.invalid` host that refuses any other host. The Vertex AI and Bedrock suites have no key: they use cloud credentials (Application Default Credentials for Vertex AI; the AWS credential chain or `LARI_TEST_LIVE_BEDROCK_PROFILE` for Bedrock), require `LARI_TEST_LIVE_VERTEX_PROJECT_ID`, `_LOCATION` and `_MODEL`, or `LARI_TEST_LIVE_BEDROCK_REGION` and `_MODEL`, and their dry runs use in-process fakes of the SDK clients instead of a fake HTTP upstream. The Runway suite spends real money per render and the adapter has no cancel route: its video scenarios stay skipped until `LARI_TEST_LIVE_RUNWAY_COST_USD` (the cost of one render, no default) is set and the cap covers it, and waiting for the render also needs `LARI_TEST_LIVE_RUNWAY_WAIT=1`. The OpenAI suite (speech and image only) needs `LARI_TEST_LIVE_OPENAI_SPEECH_MODEL` and `_IMAGE_MODEL`, declares 0.05 USD for the image (`_IMAGE_COST_USD`) and needs a cap of 0.10 USD to run both scenarios. The Gemini tests (`LARI_TEST_LIVE_GEMINI=1`, key of a paid-plan project) need none; the video scenario is skipped until the cost cap is raised, see the [Gemini guide](gemini.md). The ComfyUI test (`LARI_TEST_LIVE_COMFYUI=1`) runs against your own server, needs no key and has no cost cap; see the [ComfyUI guide](comfyui.md). The VoiceStudio test (`LARI_TEST_LIVE_VOICESTUDIO=1`) also runs against your own server, takes an optional key, has no cost cap and uses `LARI_TEST_LIVE_VOICESTUDIO_BASE_URL`, `_PROFILE_ID`, `_MODEL_ID`, `_REFERENCE_FILE` and `_ALLOW_CLONE`; see the [runbook](../operations/live-provider-tests.md#voicestudio-local-service) and the [VoiceStudio guide](voicestudio.md#limitations). Live tests can spend real money, so run them by hand with a key that has a spending limit.

`Lari.AI.Core` may reference only `Microsoft.Extensions.AI.Abstractions` as an external package; `CoreProviderIsolationTests` in the architecture tests enforces it.
