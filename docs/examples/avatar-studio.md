← [Examples](index.md) · [Documentation home](../README.md)

# Talking avatar and voice studio

This example shows how the media generation contracts work together in one flow: design a voice, clone a voice only after a consent check, speak a script, turn the speech and a portrait into a talking-avatar video with a restartable job, save the files and price the calls. It is for adopters who want to see what a host must add around the contracts: a consent gate, a poll loop, a stored job handle and a usage ledger. It runs offline with fakes that stand in for the providers.

## What it shows

- The tenant-aware providers ([generation contracts](../core/generation.md)): `ISpeechSynthesisClientProvider`, `IVoiceDesignClientProvider`, `IVoiceCloningClientProvider` and `ITalkingAvatarGenerationClientProvider` resolve a client per tenant and module, only when the module is enabled.
- Voice design in two steps: `VoiceDesignRequest` returns previews and stores nothing; `VoiceCreationRequest` creates the voice after a person picks.
- A **consent gate** for voice cloning that is the example's own code. Core does not enforce consent; the gate refuses to call the provider without a valid record.
- `TalkingAvatarGenerationRequestValidator.Validate` before any provider call.
- The restartable job pattern: `IAsyncGenerationClient.SubmitAsync` with an idempotency key, a saved `GenerationJobHandle`, a poll loop the example owns (Core has none) and a `--resume` that finishes the job from the saved handle with a new client instance.
- Local storage of the results through `IObjectStorage` (`Lari.AI.Storage.Local`).
- Usage and cost: a generation budget reservation, `IGenerationCostCalculator` with a fixed rate card (the fakes have no catalog price, so the sample sets `Lari:Billing:RecordGenerationUsage=false` and records the rate-card cost itself; a host whose cost should follow the Pricing screen leaves the setting on and gets [automatic recording](../core/billing-and-pricing.md#automatic-recording-of-generation-calls) through `IGenerationUsageRecorder`) and `IGenerationUsageStore` ([billing and pricing](../core/billing-and-pricing.md#generation-pricing)).

## Architecture

```mermaid
sequenceDiagram
    participant U as Console
    participant G as Consent gate (sample code)
    participant V as Voice clients (design, clone, speech)
    participant A as Talking avatar client
    participant S as Storage local
    U->>V: DesignAsync(description)
    V-->>U: previews
    U->>V: CreateVoiceAsync(pick)
    U->>G: consent record valid?
    G-->>U: allow or refuse clone
    U->>V: SynthesizeAsync(script, voice)
    V-->>U: audio
    U->>A: SubmitAsync(portrait, audio, idempotency key)
    loop poll with backoff
        U->>A: GetStatusAsync(handle)
    end
    U->>A: GetResultAsync(handle)
    A-->>U: video, thumbnail, subtitle
    U->>S: save outputs
```

Offline, one module `fake-media` is registered behind the four providers. Speech, voice design and cloning use the fakes of `Lari.Samples.Common`. The avatar client is the example's `FileBackedAvatarClient`: it keeps the provider-side job state (jobs, idempotency keys, status counts) in a small file, so a new client instance, or a new process, finds the job another one submitted, as a real provider's server would allow.

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Core` | The generation contracts, the validator, the billing contracts. |
| `Lari.AI.Runtime` | The tenant-aware providers, module enablement, the cost calculator, the budget and usage services. |
| `Lari.AI.Storage.Local` | `IObjectStorage` on a local folder. |
| `Lari.AI.Providers.ElevenLabs`, `Lari.AI.Providers.VoiceStudio`, `Lari.AI.Providers.HeyGen`, `Lari.AI.Providers.MuseTalk` | Real mode only: the adapters (`elevenlabs-media`, `voicestudio-media`, `heygen-media`, `musetalk-media`). |
| `Lari.Samples.Common` (not a package) | The speech, voice design, cloning and avatar fakes and `AddLariSampleHost`. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else: no key, no network.

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.AvatarStudio -- --out $env:TEMP\avatar-out
dotnet run --project Lari/Lari.Samples.AvatarStudio -- --out $env:TEMP\avatar-out --max-polls 2
dotnet run --project Lari/Lari.Samples.AvatarStudio -- --out $env:TEMP\avatar-out --resume
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.AvatarStudio -- --out /tmp/avatar-out
```

Options: `--out <dir>` (default `out/avatar-studio` in the current folder, ignored by git; give the example a folder of its own, because the local storage provider refuses one that already holds files it did not write), `--pick <n>` (the voice preview, default 1), `--max-polls <n>` (default 10), `--resume`, `--consent <file>` (default `data/consent-example.json`) and `--json`. With `--max-polls 2` the run stops after two checks with exit code 3 and a saved `handle.json`; the next run with `--resume` finishes the same job.

The output folder holds `speech.wav`, `avatar.mp4`, `avatar.srt`, `avatar.png`, `handle.json` and a `.lari.json` sidecar file per stored object (written by the local storage provider). Never commit generated media or a handle.

## Expected output

An offline run prints these lines every time (the smoke test asserts them; the 152 characters come from `data/script.txt`):

```text
LARI sample: Talking avatar and voice studio
Mode: offline

== Step 1: Resolve the providers for the tenant
speech: fake-media; voice design: fake-media; voice cloning: fake-media; talking avatar: fake-media
(resolved through the tenant-aware providers; the module is enabled for this tenant only)

== Step 2: Design a voice (two steps: previews first, a voice only after a pick)
previews: preview-1, preview-2 (nothing is stored yet)
voices created before the pick: 0
picked preview-1; voice profile id: voice-preview-1

== Step 3: Clone a voice only with a valid consent record
without a record: refused (no consent record was supplied)
clone calls at the provider after the refusal: 0
with the record: accepted (speaker 'Example Speaker', scope voice-cloning)
cloned voice profile: cloned-voice-0001
profiles the provider holds: 1 (ListProfilesAsync; delete them under your retention policy)

== Step 4: Speak the script
speech: 152 characters, 1644 bytes of audio/wav, saved as speech.wav

== Step 5: Talking avatar: validate, submit once, poll, fetch
two visual sources are rejected before any provider call: Provide exactly one visual source: image bytes, image URI, video bytes, or video URI.
reserved 0.50 USD of the generation budget before the first paid call
attempt avatar-attempt-1 submitted with idempotency key avatar:avatar-attempt-1; a retry with the same key got the same job: yes
the handle was saved to handle.json (its provider data is never printed)
  check 1: InProgress (check 1 of 3)
  check 2: InProgress (check 2 of 3)
  check 3: InProgress (check 3 of 3)
  check 4: Completed
waits between checks: 50 ms, 100 ms, 200 ms
saved: avatar.mp4, avatar.srt, avatar.png

== Step 6: Usage and cost
the budget reservation was released after the usage was recorded
operation         provider     units  unit cost  total
----------------  -----------  -----  ---------  -----------
speech.character  fake-speech  152    0.00002    0.00304 USD
avatar.second     fake-avatar  2      0.05000    0.10000 USD
total: 0.10304 USD (one ledger row per provider call)
ledger rows recorded: 2
handle.json holds provider data (it can contain signed URLs): keep it private and delete it when the job is done
```

How to read it:

- **Consent gate.** `ConsentGate.Evaluate` reads a record (speaker, purpose, date, scope, optional expiry) and checks it: the speaker and purpose are present, the scope contains `voice-cloning`, the date is not in the future and the record has not expired. A refusal returns before the provider is called, so the provider's clone counter stays at 0. The check is a minimum, not legal compliance: a product also verifies who the speaker is, keeps the record with the recording and honours withdrawal.
- **Idempotency.** The attempt id `avatar-attempt-1` gives the key `avatar:avatar-attempt-1`. A retry with the same key reaches the same job, so a retry never creates a second paid job. A provider that ignores the key would create a duplicate; the key helps only where the provider supports it ([generation contracts](../core/generation.md#long-running-jobs)).
- **Polling.** The loop checks, waits 50 ms, 100 ms, then 200 ms (doubling, capped) and gives up after `--max-polls` checks. A stopped run leaves the job running at the provider and the handle on disk. Real providers use longer waits (seconds); the offline waits are short so the run is quick.
- **Resume.** `--resume` reads `handle.json`, builds a new client and a new host, checks the same job and fetches the result. It submits nothing, so it costs one job, not two.
- **Provider data.** `ProviderData` of the handle may hold signed URLs. It is written to `handle.json` and never printed or logged.
- **Cost.** Each provider call is priced once and recorded once. The example reads the call-level usage of the avatar result a single time and does not add it across the items of a result (some providers repeat call-level usage on every image of a result). A budget reservation is taken before the first paid call and released after the usage is recorded.

## Real mode

Real mode uses ElevenLabs for speech and voice design, an operator-hosted VoiceStudio service for cloning, and HeyGen (or an operator-hosted MuseTalk service) for the avatar. It is opt-in, costs money (a HeyGen render is billed per video) and sends the script, the portrait and the synthesized audio to those providers. It needs `LARI_SAMPLE_MODE=real` and `LARI_SAMPLE_CONFIRM_COST=1`, and refuses to run without them. The real-mode path is code and documentation only: it was not run in this repository, and no result for video creation, polling or the idempotency behavior of a live provider is recorded here.

| Variable | Needed for |
| --- | --- |
| `ELEVENLABS_API_KEY` | Speech and voice design. |
| `HEYGEN_API_KEY` | The avatar, unless `LARI_SAMPLE_AVATAR_PROVIDER=musetalk`. |
| `LARI_SAMPLE_MUSETALK_BASE_URL` | The avatar with `LARI_SAMPLE_AVATAR_PROVIDER=musetalk` (an operator-hosted GPU service; no default). |
| `LARI_SAMPLE_VOICESTUDIO_BASE_URL` | Cloning (an operator-hosted service; no default). Without it cloning is skipped. |
| `LARI_SAMPLE_CONSENTED_AUDIO` | The path of a recording you own and have consent for. Cloning in real mode needs it and a valid `--consent` record. |

Enter keys with the secure prompt of [live provider tests](../operations/live-provider-tests.md) and keep them in the environment of that terminal only; never put one in a file or on a command line:

```powershell
$env:LARI_SAMPLE_MODE = "real"
$env:LARI_SAMPLE_CONFIRM_COST = "1"
$secure = Read-Host -AsSecureString "ElevenLabs key"
$env:ELEVENLABS_API_KEY = [System.Net.NetworkCredential]::new("", $secure).Password
$secure = Read-Host -AsSecureString "HeyGen key"
$env:HEYGEN_API_KEY = [System.Net.NetworkCredential]::new("", $secure).Password
dotnet run --project Lari/Lari.Samples.AvatarStudio -- --out $env:TEMP\avatar-out
```

The real avatar request is capped at 15 seconds. A voice clone and its reference audio are biometric-adjacent data: use only a recording you own and have consent for, retain it under your own policy and delete the provider voice when you are done (`ListProfilesAsync` shows what the provider holds; deletion is the provider's own control).

## What the example does not do

- No HTTP route and no UI: the contracts have none, so the example is a console host.
- No content moderation and no content-authenticity marking (watermark or provenance): the contracts have none. A product that publishes synthetic media should add its own.
- No retention or deletion of the cloned voice and its reference audio: the contract lists and reads profiles, and deletion is a provider control. The consent record and the retention policy are yours.
- No committed media: the portrait is a one-pixel synthetic placeholder and every output is generated at run time into a folder that git ignores.

## Extension points

- Another provider: register the adapter package (`AddElevenLabs()`, `AddVoiceStudio()`, `AddHeyGen()`, `AddMuseTalk()`) and name its module; the example resolves clients by module name.
- A real consent store: replace `ConsentGate.Evaluate` with a lookup in your own record store and keep calling `CloneIfConsentedAsync`.
- A queue: the poll loop is a plain method; call `GetStatusAsync` from a scheduler or a worker instead.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| Exit code 3 and "stopped after N checks" | The job is still running at the provider. Run again with `--resume`, or raise `--max-polls`. |
| "There is no saved handle to resume from" | `--resume` needs the `handle.json` of the same `--out` folder. |
| A provider returns no client | The tenant-aware provider returns `null` for an unknown module or a module with an empty resolved configuration, and throws `ModuleNotEnabledException` for a disabled one. |
| Real mode prints "Real mode needs ..." | Set the variables in the table in this terminal; nothing was started. |

## Related documentation

- [Generation contracts](../core/generation.md), [billing and pricing](../core/billing-and-pricing.md#generation-pricing), [storage](../storage/index.md) and the [provider guides](../providers/index.md#media-generation).
- [Sample template](sample-template.md) and [example index](index.md).
