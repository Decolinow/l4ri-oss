← [Providers](index.md) · [Documentation home](../README.md)

# VoiceStudio speech and voice profiles

`Lari.AI.Providers.VoiceStudio` is a client adapter for an operator-hosted VoiceStudio service. The NuGet package does not include VoiceStudio, model weights, a GPU runtime, voice storage or a consent workflow.

## Capabilities and registration

The module id is `voicestudio-media`. `AddVoiceStudio()` registers its module descriptor, a named HTTP client, an `ISpeechSynthesisClientFactory` and an `IVoiceCloningClientFactory`. The host still owns provider selection, tenant module enablement, secrets, and where generated or reference audio is stored.

```csharp
services.AddVoiceStudio();
```

The adapter implements these operations:

| Lari.AI contract | VoiceStudio request | Result |
| --- | --- | --- |
| `ISpeechSynthesisClient.SynthesizeAsync` | `POST /v1/audio/speech` with JSON text, saved voice id, model, output format and, when the request names one, the language | Audio bytes in `SpeechSynthesisResult.Content`; `StorageKey` is empty. |
| `IVoiceCloningClient.ListProfilesAsync` | `GET /profiles` | Profile ids and available display metadata. |
| `IVoiceCloningClient.GetReferenceAudioAsync` | `GET /profiles/{id}/audio` | Bounded audio bytes and content type. |
| `IVoiceCloningClient.CloneAsync` | `POST /profiles` as multipart form data | A new profile id and name. |

## Request flows

```mermaid
sequenceDiagram
    participant App as Host or media workflow
    participant LARI as LARI generation contract
    participant VS as VoiceStudio service
    App->>LARI: Synthesize text with saved VoiceProfileId
    LARI->>VS: POST /v1/audio/speech
    VS-->>LARI: Audio response
    LARI->>LARI: Check non-empty body, audio content type and size limit
    LARI-->>App: SpeechSynthesisResult with bytes
```

Voice-profile cloning uploads the caller-provided reference recording to `POST /profiles`. The adapter sends `name`, `kind=clone`, optional reference text and instructions, language (defaults to `Auto`), optional seed, and the file under `ref_audio`. It does not upload from a URL or from object storage; the host must materialize the bytes.

## Configuration

All parameters belong to `Modules:voicestudio-media:*`. The environment-variable form replaces each colon with `__`, for example `Modules__voicestudio-media__BaseUrl`.

| Parameter | Required / default | Effect |
| --- | --- | --- |
| `BaseUrl` | No; `http://localhost:3900` | Absolute service root without user info, query or fragment. Its host must be one the operator lists (see [Operator host policy](#operator-host-policy)); it must use HTTPS, or HTTP for a listed loopback host when the operator opts in. The default only works with that opt-in. |
| `ApiKey` | Optional; no key | Sent as a bearer token when set. This is a secret. |
| `ModelId` | No; `tts-1` | Default speech engine id. A request-level `ModelId` overrides it. |
| `OutputFormat` | No; `mp3` | Default format: `mp3`, `opus`, `aac`, `flac`, `wav` or `pcm`. A request-level `OutputFormat` overrides it. |
| `TimeoutSeconds` | No; `1200` | Per-request deadline for synthesis, profile listing, audio retrieval or cloning; the default allows for a cold local model start. |
| `MaxTextCharacters` | No; `4096` | Maximum synthesis text length. |
| `MaxRequestBytes` | No; `50 MiB` | Maximum reference-audio upload size for profile cloning. |
| `MaxResponseBytes` | No; `50 MiB` | Maximum audio response size, including profile reference audio. |

Non-positive numeric values fall back to their defaults. Invalid absolute URLs, base URLs the operator policy does not accept and unsupported output formats are rejected when the client is created, before any request. The `HttpClient` itself has no fixed timeout; the adapter applies `TimeoutSeconds` to each request.

## Operator host policy

The host operator, not the tenant, decides which hosts the adapter may send the bearer key to. The policy `VoiceStudioHostPolicy` is read from host configuration under `Lari:Providers:VoiceStudio` and uses the same rule and key names as the [WhatsApp](../channels/whatsapp.md#graph-api-address-policy) and [Anthropic](index.md) policies (`ProviderEndpointPolicy`):

| Key | Default | Effect |
| --- | --- | --- |
| `Lari:Providers:VoiceStudio:AllowedBaseHosts` | empty (nothing is accepted) | Hosts a `BaseUrl` may use, as a comma-separated value or indexed children. An entry matches the host itself and its subdomains, over https only. An IP literal, `localhost` or a `*.localhost` name matches only an exact entry. |
| `Lari:Providers:VoiceStudio:AllowInsecureLoopback` | `false` | Accepts an `http` `BaseUrl` for a loopback host that is also listed by its exact name. |
| `Lari:Providers:VoiceStudio:AllowInsecurePrivateNetwork` | `false` | Accepts an `http` `BaseUrl` for a private-network IP literal (IPv4 `10/8`, `172.16/12`, `192.168/16`, or IPv6 `fc00::/7`) that is also listed by its exact address. A host name, a public address or a loopback address is never accepted by this key. Any other `http` URL is rejected. |

A tenant's `BaseUrl` must fall inside this list; a tenant cannot add to it (the former tenant parameter `AllowedHttpHosts` no longer exists). A rejected address throws `ArgumentException` naming `VoiceStudio` and the host, never the key, from the factories before a client is built, so no request carries the key to it. The named HTTP client `lari-voicestudio-media` never follows a redirect, and the transport treats any 3xx answer as an error.

A deployment that uses the local service at the default `http://localhost:3900` opts in explicitly:

```json
{
  "Lari": {
    "Providers": {
      "VoiceStudio": {
        "AllowedBaseHosts": "localhost",
        "AllowInsecureLoopback": true
      }
    }
  }
}
```

A remote service lists its host and uses https, for example `"AllowedBaseHosts": "voices.example.com"`. A service on a private-network name (for example `http://voicestudio:3900`) is not loopback and must be put behind https. A service reached on a private address of an internal bridge, such as the gateway of a local container network, can stay on http when the operator lists that exact address and sets `AllowInsecurePrivateNetwork`, for example `"AllowedBaseHosts": "172.18.0.1"`. Plain http carries the bearer key, and the audio, unencrypted on that network, so use it only where every host on the network is trusted, or run the service without a key.

## Synthesis behavior

A synthesis request requires a nonblank `VoiceProfileId`, nonblank text, and a supported output format. The adapter does not check that the profile id exists before calling the service. The request's model, voice, format and text are sent to the OpenAI-compatible `v1/audio/speech` route. `Settings` may include `instructions` (or `instruct`) and numeric `speed`; setting names are matched without case sensitivity.

The adapter accepts an audio response with a declared `audio/*` content type, rejects an empty body or a declared non-audio type, and enforces `MaxResponseBytes` while streaming. If the service omits the content type, the adapter infers one from the configured `OutputFormat`.

## Voice-profile behavior

`ListProfilesAsync` accepts a JSON array, an object with a `profiles` array, or an object with an `items` array. Each returned item needs `id` or `voice_id`; entries without either are skipped. `GetReferenceAudioAsync` URL-escapes the id and returns only a bounded audio response.

`CloneAsync` requires a name and non-empty audio bytes whose declared content type starts with `audio/`. It strips directory components from the uploaded filename and sends the remaining base name. The service response must include `id` or `profile_id`; otherwise the operation fails.

The voice-cloning client the factory creates also implements `IVoiceStudioServiceOperations` (namespace `Lari.AI.Providers.VoiceStudio.VoiceCloning`), so a host that resolved the client through the tenant-aware provider can cast to it. The same module configuration, host policy, key and timeout apply:

- `GetServiceStatusAsync` reads `GET /health`, `GET /engines/tts` and `GET /model/status` and returns `VoiceStudioServiceStatus(ActiveEngine, ActiveModel, Version, ModelLoaded)` from the fields `active`, `active_model`, `version` and `loaded` (each null when absent; a failed model status leaves `ModelLoaded` null). VoiceStudio `0.5.6` answered `omnivoice`, `k2-fsa/OmniVoice` and `0.5.6`. The service reports no fingerprint of the loaded weights. After a start it reports its active engine about 13 seconds before the weights finish loading (`loaded` true about 27 seconds after the container start on an RTX 3050 laptop GPU), so a caller that waits for the service should wait for `ModelLoaded`.
- `DeleteProfileAsync` sends `DELETE /profiles/{id}` with the id URL-escaped. It returns true on success and false on 404; any other answer throws `VoiceStudioException`. The route is taken from the service's OpenAPI document; a real delete has not been run against a service yet.

Voice cloning is sensitive biometric processing. The adapter does not collect or verify consent, enforce retention, delete profiles on its own, or control who can use a cloned voice. The host and VoiceStudio operator must obtain and record appropriate consent and define access, deletion and retention policies before enabling cloning.

## Security, limits and failures

`BaseUrl` and `ApiKey` are resolved through Lari.AI's module configuration rules, but the host the key may reach is the operator's [host policy](#operator-host-policy): with no `AllowedBaseHosts` the adapter sends nothing anywhere, a tenant can choose only a listed host, and redirects are refused. A host value for `ApiKey` still pins the credential above tenant configuration.

Audio is read with a streaming size bound. Profile JSON is limited to 1 MiB and error bodies to 8 KiB. Non-success HTTP responses, invalid JSON, invalid audio responses, timeouts and connection failures surface as `VoiceStudioException`; its optional `StatusCode` is populated when an HTTP response exists. The adapter does not automatically retry requests.

## Limitations

`Lari.AI.Providers.VoiceStudio.Tests` covers the adapter with fake HTTP handlers (no real service): the synthesis route, body and settings, the bearer header, request and response size limits, the profile list shapes, reference-audio paths, the multipart clone upload, error mapping, timeout versus caller cancellation, configuration parsing and the `AddVoiceStudio()` registration. These tests are not run against a real VoiceStudio service or its installed speech engines, so compatibility with a given service version is not covered by default; the opt-in suite below checks it against your own service. The host policy is covered by fake-handler tests (defaults, listed and unlisted hosts, the loopback opt-in, redirect refusal, configuration binding).

### Opt-in live contract test

`VoiceStudioLiveContractTests` (`Lari/Lari.AI.Providers.VoiceStudio.Tests/Live`) calls your own VoiceStudio service through the public factories. It is skipped, with no network call, unless `LARI_TEST_LIVE_VOICESTUDIO=1`. It costs nothing per call and needs no key unless your service is behind a bearer-token proxy. The run treats the host of `LARI_TEST_LIVE_VOICESTUDIO_BASE_URL` as the one operator-listed host (with the loopback opt-in when the address is `http`), so the same rules apply as in a host. Variables: `LARI_TEST_LIVE_VOICESTUDIO_BASE_URL` (default `http://localhost:3900`), `LARI_TEST_LIVE_VOICESTUDIO_API_KEY` (optional), `LARI_TEST_LIVE_VOICESTUDIO_MAX_SECONDS` (default 60), `LARI_TEST_LIVE_VOICESTUDIO_PROFILE_ID` (a saved profile, for synthesis and reference audio), `LARI_TEST_LIVE_VOICESTUDIO_MODEL_ID` (optional engine id), and `LARI_TEST_LIVE_VOICESTUDIO_REFERENCE_FILE` plus `LARI_TEST_LIVE_VOICESTUDIO_ALLOW_CLONE=1` for the cloning scenario, which leaves a profile named `l4ri-live-<guid>` that you delete in VoiceStudio. Run it with `dotnet run --project Lari/Lari.AI.Providers.VoiceStudio.Tests -- --filter-class "*VoiceStudioLiveContractTests"`. The offline `VoiceStudioLiveHarnessTests` dry run executes the same scenarios against fake HTTP on every test run. The step-by-step procedure is in [Live provider tests](../operations/live-provider-tests.md#voicestudio-local-service).

The scenarios are `ListsProfiles`, `SynthesizesAShortPhraseWithAnExistingProfile`, `ReadsReferenceAudio` and `ClonesAndLeavesOneRecord`.

## Related documentation

- [Provider overview and registration map](index.md)
- [Module ids and configuration precedence](../modules/index.md)
- [Package inventory](../packages/index.md)
