# Lari.Samples.AvatarStudio

Talking avatar and voice studio, offline. One console process designs a voice, clones a voice only after a consent check, speaks a script, turns the speech and a portrait into a talking-avatar video through a restartable job, saves the files and prices the calls. The full guide is [docs/examples/avatar-studio.md](../../docs/examples/avatar-studio.md).

Offline by default: no key, no network, no container. Fakes from `Lari.Samples.Common` stand in for the providers behind the tenant-aware provider interfaces; the avatar job state lives in a small file, so `--resume` finishes a job with a new client instance, even in a new process.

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

## Packages used

`Lari.AI.Core`, `Lari.AI.Runtime`, `Lari.AI.Storage.Local`, `Lari.Samples.Common`, and for real mode only the adapters `Lari.AI.Providers.ElevenLabs`, `Lari.AI.Providers.VoiceStudio`, `Lari.AI.Providers.HeyGen` and `Lari.AI.Providers.MuseTalk`.

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else.

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.AvatarStudio -- --out $env:TEMP\avatar-out
dotnet run --project Lari/Lari.Samples.AvatarStudio -- --out $env:TEMP\avatar-out --max-polls 2   # stops with exit code 3 and a saved handle
dotnet run --project Lari/Lari.Samples.AvatarStudio -- --out $env:TEMP\avatar-out --resume
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.AvatarStudio -- --out /tmp/avatar-out
```

Other options: `--pick <n>`, `--consent <file>`, `--json`. The data (`data/portrait.png`, `data/script.txt`, `data/consent-example.json`) is synthetic. The default output folder `out/avatar-studio` (its own, because the local storage provider refuses a folder that holds objects of another program) is ignored by git; never commit generated media or `handle.json` (its provider data can hold signed URLs).

## Expected output (offline)

The same lines on every run. The main ones:

```text
== Step 3: Clone a voice only with a valid consent record
without a record: refused (no consent record was supplied)
clone calls at the provider after the refusal: 0
with the record: accepted (speaker 'Example Speaker', scope voice-cloning)

== Step 5: Talking avatar: validate, submit once, poll, fetch
two visual sources are rejected before any provider call: Provide exactly one visual source: image bytes, image URI, video bytes, or video URI.
attempt avatar-attempt-1 submitted with idempotency key avatar:avatar-attempt-1; a retry with the same key got the same job: yes
  check 4: Completed
waits between checks: 50 ms, 100 ms, 200 ms
saved: avatar.mp4, avatar.srt, avatar.png

== Step 6: Usage and cost
speech.character  fake-speech  152    0.00002    0.00304 USD
avatar.second     fake-avatar  2      0.05000    0.10000 USD
total: 0.10304 USD (one ledger row per provider call)
```

The folder gets `speech.wav`, `avatar.mp4`, `avatar.srt`, `avatar.png` and `handle.json`, plus a `.lari.json` sidecar per stored object from the local storage provider.

## Real mode

Opt-in, costs money and sends the script, the portrait and the audio to the providers. It needs `LARI_SAMPLE_MODE=real`, `LARI_SAMPLE_CONFIRM_COST=1` and the variables the guide lists (`ELEVENLABS_API_KEY`, `HEYGEN_API_KEY` or `LARI_SAMPLE_MUSETALK_BASE_URL`, and for cloning `LARI_SAMPLE_VOICESTUDIO_BASE_URL` and `LARI_SAMPLE_CONSENTED_AUDIO`). Keys go in through the secure prompt of [live provider tests](../../docs/operations/live-provider-tests.md), never in a file or on a command line; service addresses have no default. Cloning needs a recording you own and have consent for. This path was not run in this repository.

## What it does not do

No HTTP route, no moderation, no content-authenticity marking, and no retention or deletion of a cloned voice (the contract lists profiles; deletion is a provider control). A cloned voice and its reference audio are biometric-adjacent data: retain and delete them under your own policy.

## How to extend

Register another adapter and name its module; replace `ConsentGate.Evaluate` with a lookup in your own consent store; call `GetStatusAsync` from a worker instead of the console poll loop.
