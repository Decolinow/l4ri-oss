← [Providers](index.md) · [Documentation home](../README.md)

# ElevenLabs (`Lari.AI.Providers.ElevenLabs`)

The package adds speech synthesis and voice design for the module `elevenlabs-media`. It references `Lari.AI.Core` only and talks to the ElevenLabs REST API with a plain `HttpClient`; there is no vendor SDK.

## Authentication, base URL and regions

Every call sends the API key in the `xi-api-key` header. The key is never put in a URL, a log line or an exception message (a response body that echoes it is redacted).

The default base URL is `https://api.elevenlabs.io`. Regional hosts such as `https://api.us.elevenlabs.io` work because the base URL is checked against the operator list `Lari:Providers:ElevenLabs:AllowedBaseHosts` (default `elevenlabs.io`; an entry matches the host itself and any of its subdomains, never a host that merely contains the name). The base URL must be an absolute `https` URL without user info, query or fragment; anything else is refused with an `ArgumentException` that names the host (never the key) when the client is created, and no request is made. The HTTP client never follows a redirect, so the `xi-api-key` header cannot reach a second host.

`AllowedBaseHosts` is host policy. The operator sets it in host configuration
(`Lari:Providers:ElevenLabs:AllowedBaseHosts`, comma-separated or indexed
children); a host that must use a gateway adds the gateway host there on purpose.
The tenant module parameter `AllowedBaseHosts` can only narrow the operator list
(an entry that is a listed host or one of its subdomains); it can never add a host,
so a tenant that sets both `BaseUrl` and `AllowedBaseHosts` cannot send the key to
another host. An IP literal, `localhost` or a `*.localhost` name is accepted only
when the operator lists it by its exact name. A tenant whose `BaseUrl` is outside the operator
list fails when the client is created.

## Module parameters

Tenant values override host values the way every module does. Only `ApiKey` is secret, and it needs an encryption service to be stored per tenant.

| Parameter | Required | Secret | Default | Meaning |
| --- | --- | --- | --- | --- |
| `ApiKey` | yes | yes | none | ElevenLabs API key. |
| `BaseUrl` | no | no | `https://api.elevenlabs.io` | API base URL. |
| `ModelId` | no | no | `eleven_flash_v2_5` | Text-to-speech model. Pre-filled with the cheapest current model; `eleven_multilingual_v2` and `eleven_v3` cost twice as much per character. |
| `DefaultVoiceId` | no | no | none | Voice used when a request names none. Required in practice: pick one of your account's voices (ElevenLabs retires its default voices on 2026-12-31, so none is pre-filled). |
| `OutputFormat` | no | no | `mp3_44100_128` | Speech output format. |
| `DesignModelId` | no | no | `eleven_multilingual_ttv_v2` | Voice design model. |
| `DesignOutputFormat` | no | no | `mp3_44100_128` | Voice design preview format. |
| `Stability` | no | no | `0.55` | Voice stability, 0 to 1. |
| `SimilarityBoost` | no | no | `0.75` | Similarity boost, 0 to 1. |
| `Style` | no | no | `0` | Style exaggeration, 0 to 1. |
| `Speed` | no | no | `1` | Speech speed, 0.7 to 1.2. |
| `ApplyTextNormalization` | no | no | `auto` | `auto`, `on` or `off`. |
| `MaxTextCharacters` | no | no | `10000` | Longest text sent in one call. |
| `TimeoutSeconds` | no | no | `120` | Timeout of one call. |
| `MaxRetryAfterSeconds` | no | no | `60` | Longest `Retry-After` waited out before a retry; a longer one ends the call with the rate-limit failure. |
| `MaxRetries` | no | no | `3` | Retries after a rate limit or a server error. |
| `RetryBaseDelaySeconds` | no | no | `2` | Base of the exponential retry delay. |
| `MaxResponseBytes` | no | no | `52428800` | Largest audio response read. |
| `AllowedBaseHosts` | no | no | `elevenlabs.io` | Hosts the base URL may use; can only narrow the operator list `Lari:Providers:ElevenLabs:AllowedBaseHosts`. |
| `ZeroRetention` | no | no | `false` | Speech sends `enable_logging=false` (the request's `ZeroRetention` wins). Enterprise accounts only; a refusal is an error and is not repeated. Voice design is not covered. |

## Operations and endpoints

`ISpeechSynthesisClient.SynthesizeAsync` calls `POST /v1/text-to-speech/{voice_id}?output_format=...`. The voice is `VoiceProfileId` or `DefaultVoiceId`; the model, format and the four voice settings (`stability`, `similarity_boost`, `style`, `speed` in `SpeechSynthesisRequest.Settings`) fall back to the module values. `language_code` is sent only for models that honour it (`eleven_flash_v2_5`, `eleven_turbo_v2_5`, `eleven_v3`). The response body is the audio and is returned in `SpeechSynthesisResult.Content` with an empty `StorageKey`.

```json
{
  "text": "Hello there",
  "model_id": "eleven_multilingual_v2",
  "voice_settings": { "stability": 0.55, "similarity_boost": 0.75, "style": 0, "speed": 1, "use_speaker_boost": true },
  "apply_text_normalization": "auto"
}
```

`IVoiceDesignClient.DesignAsync` calls `POST /v1/text-to-voice/design` and returns previews; nothing is created. The preview text must have 100 to 1000 characters unless `AutoGenerateText` is set, and `should_enhance` is always `false`. `CreateVoiceAsync` calls `POST /v1/text-to-voice` with the id of the preview a human chose and returns the new voice id, usable as a `VoiceProfileId`.

```json
{ "voice_description": "A calm, warm narrator voice", "model_id": "eleven_multilingual_ttv_v2", "text": "(100 to 1000 characters)", "should_enhance": false }
```

Cloning a real voice is out of scope: no request carries reference audio. The `preview_url` of a created voice is returned and never fetched.

## Errors

| Status | Category | Retried |
| --- | --- | --- |
| 400, 422 | `InvalidRequest` (the validation message is in the exception) | no |
| 401, 403 | `Unauthorized` | no |
| 404 | `NotFound` (names the voice) | no |
| 409, 429 | `RateLimited` | yes, after `Retry-After`, at most `MaxRetries` |
| 5xx | `Unavailable` | yes, with exponential delay, at most `MaxRetries` |
| timeout after the request was sent | `IsOutcomeUnknown = true` | never: the call may already have been billed |

All of them surface as `ElevenLabsException` (an `HttpRequestException`) with `Category` and `RetryAfter`. A cancellation by the caller is not wrapped.

## Limits per model

Text limits and supported languages depend on the model; see the [models page](https://elevenlabs.io/docs/overview/models) of ElevenLabs. The client refuses text above `MaxTextCharacters` before sending it. Prices change: see the vendor pricing page; this package reports the model and does not price calls.

## Registration and tenant configuration

```csharp
services.AddElevenLabs();
```

The call registers the descriptor `elevenlabs-media`, the options and the factories for `ISpeechSynthesisClientFactory` and `IVoiceDesignClientFactory`. The host key is read from `Modules:elevenlabs-media:ApiKey`, then `Lari:Providers:ElevenLabs:ApiKey`, then `ELEVENLABS_API_KEY`. Enable the module per tenant and set its parameters through the module administration API.

## Tests

The package tests run on recorded fixtures with the shared `FakeHttpMessageHandler`; they need no network and no credential. The audio fixture is synthetic silence. An opt-in live contract test (`ElevenLabsLiveContractTests`) calls the real service and is skipped unless `LARI_TEST_LIVE_ELEVENLABS=1`, `LARI_TEST_LIVE_ELEVENLABS_API_KEY` and `LARI_TEST_LIVE_ELEVENLABS_VOICE_ID` are set; the cost and duration caps are described in [Live contract tests](index.md#live-contract-tests). It synthesizes one short phrase; voice design and the retry and error paths are covered by the offline tests only.

## Model list

`GET /api/admin/modules/elevenlabs-media/model-options` reads `GET /v1/models` with the module's key. A model that can do text to speech is listed as `speech`, one that can only convert a voice as `voice` and any other as `other`; `?kind=` narrows the list. If the call fails the price catalog lists the models of the asked kind (`source` `price-list`).

