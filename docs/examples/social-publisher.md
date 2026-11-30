← [Examples](index.md) · [Documentation home](../README.md)

# Social publishing pipeline

`Lari.Samples.SocialPublisher` composes the five [Social](../social/index.md) adapters behind one publisher and runs a small campaign through them: a planner agent drafts the posts, a person approves, and a runner publishes with stable idempotency keys, retries what is safe to retry, reconciles an unknown outcome before it retries, schedules what the network cannot schedule, and reads every status back. It runs offline against a loopback fake of the five networks and cannot publish for real in a default run. It is for a reader who wants to see why publishing needs more than one `PublishAsync` call.

## What it shows

- **One publisher, five adapters.** `AddMeta`, `AddX`, `AddLinkedIn`, `AddYouTube` and `AddTikTok` register their adapters and `CompositeContentPublisher` selects one by network id ([Social packages](../social/index.md)). Instagram is out of scope.
- **A planner agent with a typed tool.** `campaign-planner` calls `propose_post` once per target; the arguments are validated in the tool and the runner reads the proposals from the tool's collector, never from the model's text.
- **An idempotency key per post.** `campaign.post.network` is passed as `PublishableContent.IdempotencyKey` and is identical on every retry and every re-run. A post without a key fails with `missing_idempotency_key` before any network call.
- **Failure handling from the result alone.** The runner reads `PublishResult`, not platform codes: `Retryable` decides a retry and `RetryAfter` (from the `Retry-After` header) replaces its own backoff; a non-retryable error (`media_not_supported`) stops that post only; an unknown outcome or a non-retryable `server_error` (a `5xx` may follow a created post) is never retried, it is reconciled first: from the identifier the failed result carries (`ReconciliationId`, read with the status adapter) and, only when there is none, by looking for the post on the account. See [Publish failures](../social/index.md#publish-failures-retry-after-and-reconciliation).
- **Scheduling.** Facebook schedules natively (`facebook.scheduled_publish_at`, [platform metadata](../social/platform-metadata.md)); the runner holds the other posts until their due time on an injected clock and records the due time in a ledger.
- **Status polling** with `IContentPublishingStatusResolver`, with `PermalinkUrl` treated as optional, and **account routing** through an `ISocialAccountCredentialResolver` with two X accounts.

## Architecture

```mermaid
flowchart LR
    PLAN["campaign-planner agent (scripted, propose_post tool)"] --> APPR["Person approval"]
    APPR --> RUN["CampaignRunner (keys, retry, schedule, ledger)"]
    RUN --> PUB["IContentPublisher (CompositeContentPublisher)"]
    PUB --> M["Meta"]
    PUB --> Y["YouTube"]
    PUB --> T["TikTok"]
    PUB --> L["LinkedIn"]
    PUB --> X["X"]
    RUN --> ST["IContentPublishingStatusResolver"]
    RUN --> LOC["IPostLocator (only when a failed result carries no identifier)"]
    FAKE["FakeSocialUpstream (https, loopback)"] -.-> M
    FAKE -.-> Y
    FAKE -.-> T
    FAKE -.-> L
    FAKE -.-> X
```

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Social` | The publishing ports, `CompositeContentPublisher`, the status resolver and the metadata keys. |
| `Lari.AI.Social.Meta`, `.X`, `.LinkedIn`, `.YouTube`, `.TikTok` | The five adapters. |
| `Lari.AI.Storage.Local` | The video is read from the tenant's `social-media` storage; the sample writes a synthetic one there. |
| `Lari.AI.Core`, `Lari.AI.Runtime` | The planner agent and its tool. |
| `Lari.Samples.Common` (not a package) | `ScriptedChatClient`, `AddLariSampleHost`, `FakeSocialUpstream`, `ManualTimeProvider`, `SampleConsole`. |

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else. Real mode needs a developer app and an account per network.

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.SocialPublisher
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.SocialPublisher
```

`--approve-each` asks on the console before each post, `--json` prints the report as one JSON object. The run takes a few seconds: the waits advance a simulated clock instead of sleeping.

## Expected output

The full output is in the [project README](../../Lari/Lari.Samples.SocialPublisher/README.md#expected-output-offline). The smoke test asserts these stable lines:

```text
x without a key -> missing_idempotency_key (requests sent: 0)
[t+01:00:00] x         p1-text   attempt 1: rate_limited -> Retry
[t+01:00:00] x         p1-text   retrying in 7s (Retry-After) with the same key
[t+02:01:00] tiktok    p3-video  attempt 1: upload_failed, the result carries an identifier
[t+00:00:00] facebook  p2-link   reconcile: found 100000000000001_0002 on the account, adopted without a retry
Posts created upstream: facebook 2, x 1, linkedin 1, youtube 1, tiktok 1
```

Times are offsets on the simulated clock (`t+HH:MM:SS`), so the same run prints the same lines.

## How the offline run is built

- **Upstream.** `FakeSocialUpstream` served over `https` on loopback with a throwaway self-signed certificate (created in memory, never stored or installed). The adapters' `ApiBaseUrl` points at it, and a certificate check that accepts only that certificate is installed on the adapters' HTTP clients for the run (the sample replaces their primary handler, keeping redirects off). The upstream is set not to deduplicate by key (none of the five platforms is documented to), and the sample injects a `429` with `Retry-After`, a `502` after the effect (twice) and a `503` on the TikTok video upload after its init succeeded.
- **Clock.** A `ManualTimeProvider` is registered as the `TimeProvider` (the Facebook adapter reads it to check that a schedule is in the future). The runner's waits (the due time, the backoff or `Retry-After`, the status interval) advance it instead of sleeping, so the run has no real waits.
- **Ledger.** The runner keeps a JSON ledger of what it did per job; a re-run skips a job the ledger knows. The adapters keep no such record.
- **Reconciliation.** An identifier in a failed result (TikTok's publish id after a failed upload) is read through the status adapter. `IPostLocator` stands in for a person who looks at the account, and is asked only when the result carries none (X, LinkedIn and Facebook feed posts return no identifier before their final answer): offline it reads what the fake upstream created and the ledger does not know.
- **Safety.** Tokens are random per run and never printed; the test searches the whole output for them. The request fingerprints (a prefix of a hash of the bearer value) prove which credential a request used without printing it.

## Notes and library findings

- **Which adapters accept a plain `http` loopback address.** Determined by running one post per adapter against an `http` fake (step 9 of the output, and a smoke test): Facebook, X and LinkedIn accept it; the adapters do not validate the scheme of `ApiBaseUrl`. YouTube refuses it with `invalid_init_response` because it requires the resumable-session address that the upstream returns to be `https` on a trusted host, and TikTok refuses it with `invalid_upload_url` because it requires the same of the upload address, after its init request was already sent (a real upstream would be left with an init that never got its video). Both fall in the cases `FakeSocialUpstream` could not serve over `http`, so it gained `StartHttpsAsync`, which serves the same routes over `https` with the throwaway certificate and exposes `IsTrustedCertificate` for the client's certificate callback.
- **The `Add...` methods register the status resolver.** Each of `AddMeta`, `AddInstagram`, `AddTikTok`, `AddYouTube`, `AddLinkedIn` and `AddX` registers its `IContentPublishingStatusAdapter` and, once, `CompositeContentPublishingStatusResolver` as `IContentPublishingStatusResolver` (a resolver the host registered itself is kept), so `SocialStack` registers nothing for it. An earlier build left the resolver to the host.
- **Stable errors, `Retry-After` and reconciliation identifiers.** The adapters return `ErrorKind`, `RetryAfter`, `HttpStatus` and `ReconciliationId` on a failed `PublishResult`, so the runner no longer classifies by numeric codes or by a `_outcome_unknown` suffix, and it waits the `7` seconds a `429` asked for instead of its own backoff. A `5xx` is not retryable for X, LinkedIn, the Facebook feed and the YouTube video upload, so the runner reconciles it instead of retrying.
- **No platform is documented to deduplicate by the key.** The fake is set not to deduplicate, so that a duplicate caused by a lost ledger is visible, and step 6 shows every network creating its posts again after a lost ledger: the ledger is the only protection. The Facebook feed request sends no idempotency header (the Graph API documents none for Page feed posts).
- **An unknown outcome carries an identifier only when the platform gave one.** A failed TikTok video upload carries the publish id (read through the status adapter, step 4), a lost Facebook Reel finish carries the `video_id`; X, LinkedIn, a Facebook feed post, a YouTube upload and Instagram carry none, and the result says so. For those the runner asks `IPostLocator`, which real mode does not have, so an unknown outcome there ends as `NeedsReview` and is never retried.
- **Native scheduling is checked by the request, not by the fake.** `FakeSocialUpstream` does not model Facebook scheduling: the sample asserts that the feed request carries `scheduled_publish_time` and `published=false`, and simulates the post going live by moving the status of the item at the scheduled instant.
- **Modules must be enabled for the tenant.** The storage resolver refuses `storage-local` until it is enabled for the tenant, like the agent modules (`EnableSampleModulesAsync` takes the names).

## Real mode

Opt in with `LARI_SAMPLE_MODE=real` and `LARI_SAMPLE_CONFIRM_COST=1`. It is code and documentation only here, not run. The variables are listed in the [project README](../../Lari/Lari.Samples.SocialPublisher/README.md#real-mode); a network without its variables is skipped, and secrets are entered with the secure prompt of [live provider tests](../operations/live-provider-tests.md), never on a command line or in a file. Without `--publish` nothing is sent. With it, each post needs a console confirmation and only drafts and private posts go out (Facebook unpublished, YouTube private, TikTok inbox); X and LinkedIn posts are always public and need `--allow-public-posts` as well. Posts and video leave your machine; X API access can be paid.

## Extension points

- Give `SocialStackOptions.ChatClient` a real model for the planner.
- Replace `SampleCredentialResolver` with your credential store (the adapters never refresh a token).
- Replace the JSON `PublishLedger` with a durable store, and implement `IPostLocator` against the network or a review screen.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| `ModuleNotEnabledException` for `storage-local` | Enable the storage and social modules for the tenant before the first publish. |
| `invalid_upload_url` (TikTok) or `invalid_init_response` (YouTube) against a local fake | The fake must be `https`; use `FakeSocialUpstream.StartHttpsAsync` and accept its certificate for that client only. |
| `No service for type IContentPublishingStatusResolver` | Add at least one social package (`AddMeta`, `AddX`, ...): the first one registers the composite resolver. Or register your own resolver. |
| `facebook_schedule_in_past` | The schedule instant is not after the (simulated) clock. |

## Related documentation

[Social packages](../social/index.md), [Platform metadata](../social/platform-metadata.md), [Meta](../social/meta.md), [TikTok](../social/tiktok.md), [YouTube](../social/youtube.md), [X](../social/x.md), [LinkedIn](../social/linkedin.md), [sample template](sample-template.md).
