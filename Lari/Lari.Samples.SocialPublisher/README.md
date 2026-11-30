# Lari.Samples.SocialPublisher

A social publishing pipeline that composes five network adapters (Facebook Page, X, LinkedIn, YouTube, TikTok) behind one `IContentPublisher`, and shows what makes publishing risky: duplicate posts, retries, scheduling and status reconciliation. It runs offline against a loopback fake of the five networks and can never publish for real in a default run. The full guide is [docs/examples/social-publisher.md](../../docs/examples/social-publisher.md).

## Architecture

```mermaid
flowchart LR
    PLAN["campaign-planner agent (scripted)"] --> APPR["Person approval"]
    APPR --> RUN["CampaignRunner (idempotency keys, retry, schedule, ledger)"]
    RUN --> PUB["IContentPublisher (composite)"]
    PUB --> M["Meta (Facebook Page)"]
    PUB --> Y["YouTube"]
    PUB --> T["TikTok"]
    PUB --> L["LinkedIn"]
    PUB --> X["X"]
    RUN --> ST["IContentPublishingStatusResolver (poll)"]
    FAKE["FakeSocialUpstream (https, loopback)"] -.-> M
    FAKE -.-> Y
    FAKE -.-> T
    FAKE -.-> L
    FAKE -.-> X
```

## Packages used

`Lari.AI.Social` and the adapters `Lari.AI.Social.Meta`, `.TikTok`, `.YouTube`, `.LinkedIn`, `.X`; `Lari.AI.Storage.Local` (the video is read from the `social-media` usage); `Lari.AI.Core` and `Lari.AI.Runtime` (the planner agent); the shared `Lari.Samples.Common` (scripted model, `FakeSocialUpstream`, manual clock).

## Prerequisites

The .NET SDK in `global.json`. Offline mode needs nothing else. Real mode needs a developer app and an account per network (see Real mode).

## Run it

Windows PowerShell:

```powershell
dotnet run --project Lari/Lari.Samples.SocialPublisher
```

Linux/macOS (bash):

```bash
dotnet run --project Lari/Lari.Samples.SocialPublisher
```

Options: `--approve-each` asks on the console before each post (the default offline run approves all), `--json` prints the report as one JSON object. The run takes a few seconds: the waits (due times, backoff, `Retry-After`, status intervals) advance a simulated clock instead of sleeping.

## Expected output (offline)

```text
LARI sample: Social publishing pipeline
Mode: offline

== Step 1: The campaign-planner agent drafts the posts
Post      Network   Media              Schedule
--------  --------  -----------------  ------------
p1-text   facebook  -                  native +48h
p1-text   x         -                  runner +60m
p1-text   linkedin  -                  runner +60m
p2-link   facebook  -                  now
p3-video  youtube   videos/launch.mp4  runner +120m
p3-video  tiktok    videos/launch.mp4  runner +120m
p3-video  x         videos/launch.mp4  runner +60m

== Step 2: A person approves
Approved 7 of 7 proposals.

== Step 3: A post without an idempotency key is refused before any network call
x without a key -> missing_idempotency_key (requests sent: 0)

== Step 4: Publish: keys, retries, schedule, reconciliation, status polling
[t+00:00:00] facebook  p1-text   native, the platform publishes at t+48:00:00
[t+00:00:00] facebook  p1-text   attempt 1: published as 100000000000001_0001
[t+00:00:00] facebook  p1-text   status read 1: Processing, link: (none)
[t+00:00:00] facebook  p2-link   runner schedule, due t+00:00:00
[t+00:00:00] facebook  p2-link   attempt 1: server_error -> Unknown
[t+00:00:00] facebook  p2-link   reconcile: found 100000000000001_0002 on the account, adopted without a retry
[t+00:00:00] facebook  p2-link   status read 1: Published, link: https://social.example/100000000000001_0002
[t+00:00:00] waiting 1h00m for the due time of x/p1-text
[t+01:00:00] x         p1-text   runner schedule, due t+01:00:00
[t+01:00:00] x         p1-text   attempt 1: rate_limited -> Retry
[t+01:00:00] x         p1-text   retrying in 7s (Retry-After) with the same key
[t+01:00:07] x         p1-text   attempt 2: published as 1900000000000000003
[t+01:00:07] x         p1-text   status read 1: Published, link: (none)
[t+01:00:07] x         p3-video  runner schedule, due t+01:00:00
[t+01:00:07] x         p3-video  attempt 1: media_not_supported -> Stop
[t+01:00:07] linkedin  p1-text   runner schedule, due t+01:00:00
[t+01:00:07] linkedin  p1-text   attempt 1: server_error -> Unknown
[t+01:00:07] linkedin  p1-text   reconcile: found urn:li:share:7000000000000000004 on the account, adopted without a retry
[t+01:00:07] linkedin  p1-text   status read 1: Published, link: (none)
[t+01:00:07] waiting 59m53s for the due time of youtube/p3-video
[t+02:00:00] youtube   p3-video  runner schedule, due t+02:00:00
[t+02:00:00] youtube   p3-video  attempt 1: published as fakevid0005
[t+02:00:00] youtube   p3-video  status read 1: Processing, link: (none)
[t+02:00:30] youtube   p3-video  status read 2: Processing, link: (none)
[t+02:01:00] youtube   p3-video  status read 3: Published, link: https://www.youtube.com/watch?v=fakevid0005
[t+02:01:00] tiktok    p3-video  runner schedule, due t+02:00:00
[t+02:01:00] tiktok    p3-video  attempt 1: upload_failed, the result carries an identifier
[t+02:01:00] tiktok    p3-video  reconcile: the failed result carried v_pub_file~v2-1.000006, status Published, adopted without a retry
[t+02:01:00] tiktok    p3-video  status read 1: Published, link: (none)

Post      Network   State                   Attempts  Remote      Id                                Link
--------  --------  ----------------------  --------  ----------  --------------------------------  -------------------------------------------
p1-text   facebook  Published               1         Processing  100000000000001_0001              (none)
p1-text   x         Confirmed               2         Published   1900000000000000003               (none)
p1-text   linkedin  Confirmed (reconciled)  1         Published   urn:li:share:7000000000000000004  (none)
p2-link   facebook  Confirmed (reconciled)  1         Published   100000000000001_0002              https://social.example/100000000000001_0002
p3-video  youtube   Confirmed               1         Published   fakevid0005                       https://www.youtube.com/watch?v=fakevid0005
p3-video  tiktok    Confirmed (reconciled)  1         Published   v_pub_file~v2-1.000006            (none)
p3-video  x         Stopped                 1         -           -                                 (none)
Posts created upstream: facebook 2, x 1, linkedin 1, youtube 1, tiktok 1
Facebook native schedule sent to the platform: True; the other networks were held by the runner until their due time.

== Step 5: Re-running the same campaign (ledger kept) publishes nothing
[t+02:01:00] facebook  p1-text   skipped: the ledger says Published (100000000000001_0001)
[t+02:01:00] facebook  p2-link   skipped: the ledger says Confirmed (100000000000001_0002)
[t+02:01:00] x         p1-text   skipped: the ledger says Confirmed (1900000000000000003)
[t+02:01:00] x         p3-video  skipped: the ledger says Stopped (media_not_supported)
[t+02:01:00] linkedin  p1-text   skipped: the ledger says Confirmed (urn:li:share:7000000000000000004)
[t+02:01:00] youtube   p3-video  skipped: the ledger says Confirmed (fakevid0005)
[t+02:01:00] tiktok    p3-video  skipped: the ledger says Confirmed (v_pub_file~v2-1.000006)
Posts created upstream: facebook 2, x 1, linkedin 1, youtube 1, tiktok 1

== Step 6: Re-running after a lost ledger: no network deduplicates by the key
[t+02:01:00] facebook  p1-text   native, the platform publishes at t+48:00:00
[t+02:01:00] facebook  p1-text   attempt 1: published as 100000000000001_0007
[t+02:01:00] facebook  p1-text   status read 1: Published, link: https://social.example/100000000000001_0007
[t+02:01:00] facebook  p2-link   runner schedule, due t+00:00:00
[t+02:01:00] facebook  p2-link   attempt 1: published as 100000000000001_0008
[t+02:01:00] facebook  p2-link   status read 1: Published, link: https://social.example/100000000000001_0008
[t+02:01:00] x         p1-text   runner schedule, due t+01:00:00
[t+02:01:00] x         p1-text   attempt 1: published as 1900000000000000009
[t+02:01:00] x         p1-text   status read 1: Published, link: (none)
[t+02:01:00] x         p3-video  runner schedule, due t+01:00:00
[t+02:01:00] x         p3-video  attempt 1: media_not_supported -> Stop
[t+02:01:00] linkedin  p1-text   runner schedule, due t+01:00:00
[t+02:01:00] linkedin  p1-text   attempt 1: published as urn:li:share:7000000000000000010
[t+02:01:00] linkedin  p1-text   status read 1: Published, link: (none)
[t+02:01:00] youtube   p3-video  runner schedule, due t+02:00:00
[t+02:01:00] youtube   p3-video  attempt 1: published as fakevid0011
[t+02:01:00] youtube   p3-video  status read 1: Published, link: https://www.youtube.com/watch?v=fakevid0011
[t+02:01:00] tiktok    p3-video  runner schedule, due t+02:00:00
[t+02:01:00] tiktok    p3-video  attempt 1: published as v_pub_file~v2-1.000012
[t+02:01:00] tiktok    p3-video  status read 1: Published, link: (none)
Posts created upstream: facebook 4, x 2, linkedin 2, youtube 2, tiktok 2
Every network created its posts again. The adapters forward the key (Facebook feed posts send none), but none of the
five platforms is documented to deduplicate by it, so the runner's ledger is the only protection against a duplicate.

== Step 7: The native Facebook schedule comes due
[t+48:00:00] the platform publishes the scheduled post; the runner reads the status of the jobs still unconfirmed
[t+48:00:00] facebook  p1-text   status read 1: Published, link: https://social.example/100000000000001_0001
facebook p1-text -> Confirmed (Published)

== Step 8: Account routing
x via acct-red: published
x via acct-blue: published
Each request carried its own account's credential, not the host's: True (compared by fingerprint, tokens are never printed)
x with an account, adapter without routing -> network_account_routing_not_supported (requests sent: 0)
status of an account-routed post without a tenant -> channel_account_not_authorized

== Step 9: Which adapters accept a plain http loopback address
Adapter   http://127.0.0.1 base address
--------  -------------------------------
facebook  accepted
x         accepted
linkedin  accepted
youtube   refused (invalid_init_response)
tiktok    refused (invalid_upload_url)
The adapters do not validate the scheme of the base address. TikTok and YouTube refuse the upload address
their own upstream returns unless it is https, so the offline run uses an https fake with a throwaway certificate.
```

## Real mode

Real mode is code and documentation only: it has not been run against any real network. Set `LARI_SAMPLE_MODE=real` and `LARI_SAMPLE_CONFIRM_COST=1`, and the variables of each network you want (a network without them is skipped; values are never printed): Facebook `META_ACCESS_TOKEN` and `META_PAGE_ID`; X `X_BEARER_TOKEN`; LinkedIn `LINKEDIN_ACCESS_TOKEN` and `LINKEDIN_AUTHOR_URN`; YouTube `YOUTUBE_ACCESS_TOKEN`; TikTok `TIKTOK_ACCESS_TOKEN` and `TIKTOK_OPEN_ID`. Video posts need `LARI_SAMPLE_SOCIAL_VIDEO`, the path of a real video file (no default). Enter each secret with the secure prompt of [live provider tests](../../docs/operations/live-provider-tests.md) (`Read-Host -AsSecureString`, copied into the variable for that terminal only), never on a command line and never in a file.

By default nothing public is sent. Without `--publish` real mode only prints what it would send. With `--publish` it asks you to confirm each post, creates the Facebook post unpublished, uploads the YouTube video as private and sends the TikTok video to the creator's inbox as a draft. X and LinkedIn have no draft, so their posts are skipped unless you also pass `--allow-public-posts`. Some networks charge for API access (X), and every provider has its own review rules, scopes and rate limits. The text of each post, and the video, leave your machine.

## How to extend

Replace the scripted planner with a real model through `SocialStackOptions.ChatClient`, replace `SampleCredentialResolver` with your credential store, replace the `PublishLedger` file with a durable store, and give `IPostLocator` an implementation that asks the network (or a person) for the posts the ledger does not know. The runner calls the locator only for a failed result that carries no `ReconciliationId`; an identifier the adapter returned is read through the status adapter instead.
