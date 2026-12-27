← [Examples](index.md) · [Documentation home](../README.md)

# Publishing to Threads with a fake API

Publishes text posts to Threads through the real adapter, against an in-process fake of the Threads API, so nothing is ever posted.

## What it shows

- The two-step flow: create a container, read its status, publish.
- A retry with the same idempotency key reuses the container.
- A post that is too long or has no key is refused before any request.
- A server error on the publish call is not retryable, because the post may be out.

## Architecture

```mermaid
flowchart LR
    A["ThreadsPublishingApp"] --> P["IContentPublisher (Threads adapter)"] --> F["FakeThreadsApi (HTTP handler)"]
```

## Packages used

| Package | Why |
| --- | --- |
| `Lari.AI.Social.Threads` (with `Lari.AI.Social`) | The adapter and its API client. |
| `Lari.Samples.Common` (not a package) | Console helper and tenant id. |

## Prerequisites

The .NET SDK in `global.json`. No key, network or container.

## Run it

```powershell
dotnet run --project Lari/Lari.Samples.ThreadsPublishing
```

The same command works in bash. `--json` prints the report as one JSON object.

## Expected output

The output is listed in the [project README](../../Lari/Lari.Samples.ThreadsPublishing/README.md#expected-output-offline). The smoke tests assert what each step observed and that two runs print the same lines.

## Real mode

There is none: every model and provider is a fake.

## Extension points

Register `AddLariStorage()` and a storage provider with public URLs to post an image, and add approval and scheduling as in the [social publisher](social-publisher.md).

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| `provider_not_configured` | Set `Modules:threads:AccessToken` and `Modules:threads:UserId`. |

## Related documentation

[Example index](index.md), [social publisher](social-publisher.md), [sample template](sample-template.md).
