← [Social](index.md) · [Documentation home](../README.md)

# Threads

> Social adapter: publishes to a public social network account. It is not a messaging channel; see [Channels versus Social](channels-versus-social.md).

`Lari.AI.Social.Threads` publishes a text post, or text with one image, through the Threads API and reads a post back. Module id: `threads`. No video, carousel, replies, inbound events or deletion. The parent page is [Social packages](index.md).

## Capabilities and flow

- `ThreadsContentPublishingAdapter` (network `threads`): text up to 500 characters; one JPEG or PNG image up to 8 MB from the tenant's `social-media` storage, which must produce a public URL (`public_url_unsupported` otherwise). The alternative text is the `threads.alt_text` metadata entry.
- Two steps: `POST /v1.0/{user-id}/threads` creates a container, its `status` is polled until `FINISHED`, then `POST /v1.0/{user-id}/threads_publish` publishes it. The token is sent as a bearer header.
- `ThreadsPublishingStatusAdapter` calls `GET /v1.0/{id}?fields=id,permalink`: 200 `Published`, 404 `NotFound`, anything else `Unknown`.
- A selected social account supplies the token and, unless the metadata gives `externalAccountId`, the user id.

## Registration and configuration

```csharp
services.AddThreads(configuration);
```

Module `threads` (`Modules:threads:*`, fallback `THREADS_*`).

| Key | Required / default | Secret | Effect |
| --- | --- | --- | --- |
| `ApiBaseUrl` | `https://graph.threads.net` | no | Base address. |
| `AccessToken` | required unless an account credential supplies one | yes | OAuth access token. |
| `UserId` | required unless an account supplies one | no | Numeric Threads user id. |
| `RequestTimeoutSeconds` | 15 | no | Time limit of one call, 1 to 3600. |
| `ContainerPollAttempts` | 10 | no | Status reads before `container_not_ready`, 1 to 100. |
| `ContainerPollIntervalSeconds` | 3 | no | Pause between reads, 0 to 60. |

## Security, limits and failures

- Every call has a deadline, reads a bounded response and never follows redirects.
- Failures before the publish call publish nothing and are retryable when temporary. A timeout, an unclear transport failure or an unreadable success of the publish call is `outcome_unknown` and never retried; a 5xx there is not retryable.
- A retry with the same key reuses the remembered container and refuses one Threads reports as `PUBLISHED`. The default container store is process-local.
- The package does not refresh tokens; the host owns OAuth.

## Limitations

The tests use a fake HTTP handler. Scopes, app review, the accepted authorization form, rate limits and real status values are not verified against the live API.
