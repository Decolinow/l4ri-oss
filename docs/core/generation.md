← [Core](index.md) · [Documentation home](../README.md)

# Generation contracts

> **Scope of the community distribution.** The community packages provide the generation contracts and provider adapters only. They expose no HTTP route or built-in tool for generation; a host that offers generation maps its own routes and tools. For voice cloning, obtaining and recording the speaker's consent is the host's responsibility: the Core contract documents the requirement but does not enforce it.

Provider-neutral contracts for creative generation: images, video, speech, voice design, voice cloning and talking avatars, plus the shared job and download helpers. Namespaces: `Lari.AI.Core.Generation.Domain`, `Lari.AI.Core.Generation.Ports` and `Lari.AI.Core.Generation.Download`.

## Purpose and boundary

Core defines what a generation client accepts and returns and how a tenant-scoped provider is resolved. It contains no HTTP client for any vendor. Each vendor adapter (ElevenLabs, OpenAI, Google Imagen and Veo, Pollinations, Runway, fal, HeyGen, ComfyUI, MuseTalk, VoiceStudio, ...) implements the ports it supports and registers a module; the per-provider parameters, defaults and limits are in the [provider guides](../providers/index.md#media-generation). Runtime supplies the tenant-aware resolvers. A host or product decides when to call a client, stores the result and records the usage; the framework registers no HTTP route and no tool for generation (the controllers in `Lari.AI.Extensions.Web` do not expose it).

Not included: prompt authoring, asset libraries, a job queue or polling loop (Core holds none), content moderation beyond what a provider returns, and any real-voice cloning inside the voice-design contract.

## Capabilities

| Capability | Request and result | Client port (`Lari.AI.Core.Generation.Ports`) |
| --- | --- | --- |
| Image generation | `ImageGenerationRequest` (prompt, `ReferenceAsset` list, aspect ratio, count, quality, output format, `ImageModelAdapter` list, optional per-request `ModelId`) returns `ImageGenerationResult` of `GeneratedImage` | `IImageGenerationClient.GenerateAsync` |
| Image editing | `ImageEditRequest` (prompt, image bytes, content type, mask, count, quality, format) returns `ImageGenerationResult` | optional `IImageEditingClient.EditAsync` on the same client |
| Video generation | `VideoGenerationRequest` (prompt, references, `DurationSeconds`, aspect ratio, `GenerateAudio`, output storage URI) returns `VideoGenerationResult` | `IVideoGenerationClient.GenerateAsync` |
| Image to video | `VideoImageGenerationRequest` (prompt, image, duration, aspect ratio, image URI) | optional `IImageToVideoGenerationClient.GenerateFromImageAsync` |
| Speech synthesis | `SpeechSynthesisRequest` (text, `VoiceProfileId`, model, format, language, settings, `ZeroRetention`) returns `SpeechSynthesisResult` | `ISpeechSynthesisClient.SynthesizeAsync` |
| Voice design | `VoiceDesignRequest` returns `VoiceDesignResult` (previews); `VoiceCreationRequest` returns `VoiceCreationResult` | `IVoiceDesignClient` |
| Voice cloning | `VoiceCloningRequest` (name, reference audio bytes, content type, file name, reference text, language, instructions, seed) returns `VoiceCloningResult` | `IVoiceCloningClient.CloneAsync`, `ListProfilesAsync`, `GetReferenceAudioAsync` |
| Talking avatar | `TalkingAvatarGenerationRequest` returns `TalkingAvatarGenerationResult` (`GeneratedTalkingAvatar` with video, thumbnail, subtitle) | `ITalkingAvatarGenerationClient.GenerateAsync` |
| Long-running jobs | `GenerationJobHandle`, `GenerationJobStatus`, `GenerationJobState` | optional `IAsyncGenerationClient<TRequest, TResult>`, `ICancelableGenerationClient`, `IDeletableGenerationClient` |

Optional capabilities are discovered with a type test on the client (`client as IImageEditingClient`), so a provider only implements what it supports. For example `ComfyUiImageGenerationClient` implements `IImageGenerationClient`, `IImageEditingClient` and `IAsyncGenerationClient<ImageGenerationRequest, ImageGenerationResult>`, while `ElevenLabsSpeechSynthesisClient` implements only `ISpeechSynthesisClient`.

### Reference assets

`ReferenceAsset(StorageKey, ContentType, Role, Content)` points at an object already in the tenant's `IObjectStorage`. Generation ports receive the bytes (`Content`, `IsMaterialized`) only at the provider boundary; persisted records keep just the storage key. A client that needs the bytes of an unmaterialized reference cannot fetch them itself; the OpenAI image adapter, for example, rejects such a request (see its [provider guide](../providers/index.md#media-generation)).

### Voice design and voice cloning

- **Voice design** is two-step by design: `VoiceDesignRequest` (a text description) returns `VoiceDesignResult` with one `VoiceDesignPreview` per candidate (`GeneratedVoiceId`, audio, content type, duration, language). Nothing is stored by that call. A person picks a preview and `VoiceCreationRequest(Name, Description, GeneratedVoiceId, Labels)` creates the voice; `VoiceCreationResult.ExternalVoiceId` can be used as `SpeechSynthesisRequest.VoiceProfileId`. The request has no reference-audio field on purpose.
- **Voice cloning** creates a provider-managed voice from a recording: `VoiceCloningResult.VoiceProfileId` identifies it. The contract describes the reference as a *consented* recording. Core does not collect or verify consent, so the host or product must. `ListProfilesAsync` returns saved profiles as `VoiceProfileLibraryEntry` so a tenant can import them into a reviewed library, and `GetReferenceAudioAsync` returns the stored reference as `VoiceProfileReferenceAudio(Content, ContentType)`.

### Talking avatars

`TalkingAvatarGenerationRequestValidator.Validate` enforces the shared rules before a provider is called: exactly one visual source (image bytes, image URI, video bytes or video URI), a content type for bytes, and absolute `https` URIs. It returns an error message or `null`.

### Long-running jobs

A provider that exposes asynchronous jobs implements `IAsyncGenerationClient<TRequest, TResult>`: `SubmitAsync(request, idempotencyKey)` returns a `GenerationJobHandle(ProviderRequestId, ProviderName, ModelId, ProviderData)`, `GetStatusAsync(handle)` returns `GenerationJobStatus(State, FailureCode, FailureMessage, Note)` (`InProgress`, `Completed` or `Failed`) and `GetResultAsync(handle)` returns the result of a completed job (it throws `InvalidOperationException` otherwise). The caller persists the whole handle and passes it back unchanged; the client keeps no state, so another instance can check and fetch the job after a restart. `ProviderData` may hold signed URLs, so callers must not log it. `ICancelableGenerationClient.CancelAsync` is best-effort. `IDeletableGenerationClient.DeleteAsync` removes a finished job and what the provider stores for it; it returns `Deleted` (also for a job that is already gone) or `JobActive` (nothing was deleted). Fetching a result never deletes the job. Core runs no polling loop: the caller decides when to ask again.

## Execution flow

```mermaid
sequenceDiagram
    participant Caller as Host or product code
    participant Provider as I*ClientProvider (Runtime, tenant-aware)
    participant Gate as Module enablement and config
    participant Client as Vendor client
    participant Vendor as Vendor API
    Caller->>Provider: GetClientAsync(name, tenantId)
    Provider->>Gate: module enabled for tenant? resolve parameters
    Gate-->>Provider: enabled (or ModuleNotEnabledException)
    Provider-->>Caller: cached client for tenant, module and config
    Caller->>Client: GenerateAsync(request)
    Client->>Vendor: provider-specific call
    Vendor-->>Client: bytes or result URL
    Client-->>Caller: result with optional GenerationUsage
    Caller->>Caller: price and record usage, store the asset
```

`GetClientAsync(name, tenantId)` returns `null` when the name or tenant is blank or no factory has that module name, and throws `ModuleNotEnabledException` when the module is not enabled for the tenant. Resolved clients are cached per tenant, module and resolved configuration (`TenantModuleClientCache`); a client replaced by a configuration change is disposed after the retire grace period (`ModuleResolutionCacheOptions.RetireGrace`, 2 minutes by default) and all of them at host shutdown. `GetRegisteredClientNames()` lists the factory module names for pickers.

## Usage and cost

Every image, video, speech and avatar result has an optional `Usage` of type `GenerationUsage(InputTokens, OutputTokens, TotalTokens, DurationSeconds, Characters, ThinkingTokens)`. Every member is optional and a null never means zero; `IsEmpty` is true when none is set. Some providers repeat call-level usage on each image of a result, so a caller must not sum it across images (see the [provider guide](../providers/index.md#generation-usage-and-cost)).

**Recording is automatic for framework-resolved clients.** A client obtained from `IImageGenerationClientProvider`, `ISpeechSynthesisClientProvider`, `IVideoGenerationClientProvider` or `ITalkingAvatarGenerationClientProvider` is wrapped in a cost-recording decorator. After every successful call (never after a failure or a cancellation) it prices the result with `IGenerationUsageRecorder` (`GenerationUsageMeasures.ForImages`, `ForSpeech`, `ForVideo` and `ForAvatar` read the quantities from a result and, when the provider reports none, derive them: the characters of the request text, the clip duration, the reference images; the price is the administrator override, else the catalog) and writes the `GenerationUsageRecord` rows with the tenant, user, session, run and agent of the tool call that made it. A call that cannot be priced is recorded as unpriced in the usage ledger, an exhausted cost budget refuses the next call before it is sent, and a cost failure never fails the generation. The wrapper keeps the optional capabilities of the client (`IImageEditingClient`, `IImageToVideoGenerationClient`, `IAsyncGenerationClient<,>`, `ICancelableGenerationClient`, `IDeletableGenerationClient`); for a job-based client the cost is recorded when the result is fetched. `Lari:Billing:RecordGenerationUsage=false` turns it off. Details, scope and limits: [Automatic recording of generation calls](billing-and-pricing.md#automatic-recording-of-generation-calls).

A host with its own rate card still prices with `IGenerationCostCalculator` and records the `GenerationUsageRecord` itself (turn the automatic recording off then, or the same call is recorded twice, once per path); a currency budget can be reserved first. See [Billing and pricing](billing-and-pricing.md#generation-pricing).

## Registration

```csharp
services.AddLariTenantAwareProviderServices();   // Lari.AI.Runtime: resolvers for every generation port
services.AddOpenAIMediaGeneration();             // an adapter package registers a factory and a module descriptor
```

`AddLariTenantAwareProviderServices()` (`TenantAwareProviderServiceExtensions`) registers, with `TryAdd`, `IChatClientProvider`, `IImageGenerationClientProvider`, `IVideoGenerationClientProvider`, `ISpeechSynthesisClientProvider`, `IVoiceDesignClientProvider`, `IVoiceCloningClientProvider`, `ITalkingAvatarGenerationClientProvider` and `IEmbeddingGeneratorProvider`. It needs `IModuleEnablementStore`, `ISecretEncryptionService` and `IModuleRegistry`, and optionally `IModuleConfigStore`. Concrete factories, module settings and stores stay host-provided; the reference host calls it in `Lari/Lari.AI.Api/Program.cs` but registers no media adapter by default.

## Configuration

Core has no configuration keys. Each adapter declares module parameters (API key, base URL, model, timeout, allowed download hosts) resolved as host configuration (`Modules:{id}:*`), then the tenant's stored values, then declared defaults; secrets are encrypted per tenant. The keys are listed in each [provider guide](../providers/index.md).

## Security, limits and failures

- **Tenant boundary.** A client is resolved per tenant and only when the module is enabled; credentials come from that tenant's module configuration.
- **Downloaded results.** Adapters that fetch a result URL use `SafeMediaDownloader` with a `SafeMediaDownloadPolicy(ProviderLabel, AllowedHosts, MaxBytes, MaxAuxiliaryBytes)`: only `https` URLs on an allowlisted host (a host entry also matches its subdomains), never an IP literal, no credentials unless the caller's `authorizeRequest` adds a header for the provider host, at most one redirect (checked by the same rules), the size capped while reading, and the bytes must look like the expected `MediaKind` (MP4 video; PNG, JPEG or WebP image; strict UTF-8 SRT subtitle). `DownloadedMedia.ContentType` comes from the validated signature, never from the response header. Auxiliary files default to 10,000,000 bytes (`DefaultMaxAuxiliaryBytes`).
- **Destination guard.** `DownloadDestinationGuard` refuses loopback, private, link-local, carrier-grade NAT, reserved and multicast destinations and judges an IPv6 address that embeds IPv4 (mapped, NAT64, 6to4, Teredo, ISATAP) by the IPv4 it carries; a name that resolves to any forbidden address is refused as a whole. `SafeMediaHttpHandler` applies it at connect time.
- **Operator narrowing.** `SafeMediaHostPolicy.Narrow(operatorHosts, tenantHosts)` lets a tenant restrict the operator's allowlist but never widen it.
- **Cancellation and idempotency.** Submit calls accept an idempotency key only where the provider supports one; cancellation is best-effort.
- **Personal data.** A cloned voice and its reference audio are biometric-adjacent data. Retain, share and delete them under the host's own policy; `SpeechSynthesisRequest.ZeroRetention` is only a request flag that an adapter may map to a provider setting.

## Verification status

Each adapter has unit and contract tests against a fake HTTP handler (`Lari.AI.Testing.Http`); the Core request validation, safe download and job-handle contracts are covered by `Lari.AI.Core.Tests`. Live vendor calls are not part of the automated suites, so provider-side behavior (quotas, moderation, voice-clone consent enforcement, result-URL lifetimes) is unverified here. No end-to-end flow through a host route exists because the community host exposes none. The [avatar studio example](../examples/avatar-studio.md) runs the contracts end to end offline in a console host (voice design, a consent gate, speech, a restartable avatar job, storage and cost) against fakes; it does not verify provider-side behavior.

## Related documentation

- [Core index](index.md), [Billing and pricing](billing-and-pricing.md)
- [Providers: media generation](../providers/index.md#media-generation) and the per-provider guides ([ElevenLabs, fal, Gemini, HeyGen, MuseTalk, VoiceStudio and others](../providers/index.md))
- [Modules](../modules/index.md) for enablement and parameter resolution
- [Storage](../storage/index.md) for `IObjectStorage`, the home of reference assets
