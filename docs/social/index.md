← [Documentation home](../README.md)

# Social packages

The Social family publishes content to a public social network account and reads the status of that publication back. `Lari.AI.Social` owns the provider-neutral publishing contracts: publishable content, publishing adapters and their status ports, social account references and platform metadata. Network adapters implement those contracts and register independently. Each adapter has its own guide; this page holds what they share. Messaging integrations (WhatsApp, Email, gRPC) are a different family: see [Channels](../channels/index.md) and [Channels versus Social](channels-versus-social.md).

The packages do not own the application's public HTTP API, screens, credential store or tenant policy. A host decides which adapters to register and where secrets and durable state live.

## Packages

| Package | Function | Registration | Guide |
| --- | --- | --- | --- |
| `Lari.AI.Social` | Shared publishing ports, domain types, composite publisher and status resolver, platform metadata and validators. | Register implementations from the selected adapters. | This page |
| `Lari.AI.Social.LinkedIn` | LinkedIn UGC publishing (text, at most one image) and status lookup (module `linkedin`). | `AddLinkedIn(configuration)` | [LinkedIn](linkedin.md) |
| `Lari.AI.Social.Meta` | Facebook Page and Instagram publishing through Meta Graph APIs (modules `meta` and `instagram`). | `AddMeta(configuration)` and `AddInstagram(configuration)` | [Meta](meta.md) |
| `Lari.AI.Social.TikTok` | TikTok video publishing and status (module `tiktok`). | `AddTikTok(configuration)` | [TikTok](tiktok.md) |
| `Lari.AI.Social.Threads` | Threads text and image publishing and status lookup (module `threads`). | `AddThreads(configuration)` | [Threads](threads.md) |
| `Lari.AI.Social.X` | X API v2 text publishing and status lookup (module `x`). | `AddX(configuration)` | [X](x.md) |
| `Lari.AI.Social.YouTube` | YouTube video upload, status lookup and video deletion (module `youtube`). | `AddYouTube(configuration)` | [YouTube](youtube.md) |

`Lari.AI.Social` references only `Lari.AI.Core`. The adapters reference `Lari.AI.Core`, `Lari.AI.Social` and `Lari.AI.Storage`; no Social project references a Channels project and no Channels project references a Social project. The shared bounded HTTP helper (`OutboundHttp`) and the idempotency digest (`StableIdempotencyKey`) live in `Lari.AI.Core.Shared`. The Meta, TikTok and YouTube adapters use the shared Storage contract to read the media they publish; include a storage implementation when the selected workflow needs it. LinkedIn and Threads need it only for a post with an image; X needs no Storage implementation.

## Capability summary

| Adapter | Content | Account routing | Status lookup | Opt-in live suite |
| --- | --- | --- | --- | --- |
| LinkedIn | text, at most one image | yes | yes | yes |
| Meta Facebook Page | text, link, photo (URL or binary upload), Reel (native scheduling; deletion through `IFacebookPostDeleteClient`) | yes | yes | yes |
| Meta Instagram | one JPEG image or one Reel video, or 2–20 item carousel | yes | yes | yes |
| Threads | text, at most one image | yes | yes | no |
| TikTok | one video | yes | yes | yes |
| X | text | yes | yes | yes |
| YouTube (publish, delete) | one video | yes | yes | yes |

"Opt-in live suite" means a contract suite that calls the real network API with your own credentials (Threads has none); every adapter is also covered by unit tests with fake handlers. Account routing means `SupportsAccountRouting` is true when an `ISocialAccountCredentialResolver` is registered. A publish that selects an account against an adapter without account routing fails with `network_account_routing_not_supported` instead of using the host credential. An account key (`socialAccountId` or the legacy `channelAccountId`) with a blank value is refused with `network_account_selection_invalid`, also instead of using the host credential.

## Composition

Add only the adapters the host uses. A host calls the publisher, which selects the adapter by network id:

```csharp
builder.Services.AddMeta(builder.Configuration);
builder.Services.AddTikTok(builder.Configuration);

var result = await publisher.PublishAsync(content, cancellationToken); // IContentPublisher
```

`CompositeContentPublisher` returns `network_not_configured` for a network without an adapter. The host still supplies any durable stores: the in-memory stores (the Instagram container and Facebook Reel session stores) are useful for development and tests; they are not a durable production queue. The registration method names (`AddMeta`, `AddInstagram`, `AddTikTok`, `AddYouTube`, `AddLinkedIn`, `AddX`) and the module ids are the same as before the Social family existed (`AddThreads` is newer); they live in the namespace `Microsoft.Extensions.DependencyInjection`. The admin modules list shows these modules under the category `Social`.

## Configuration and credentials

Adapters read values from `Modules:{module}:{parameter}` and fall back to a `{MODULE}_{PARAMETER}` environment variable (for example `META_ACCESS_TOKEN`). Use environment variables, a secret manager or the host's secure configuration provider for credentials. Never commit API keys, OAuth access tokens or Meta app secrets. Environment-variable form for one nested setting is `Modules__youtube__PrivacyStatus=private`.

| Module | Page | Settings bound from configuration |
| --- | --- | --- |
| `threads` | [Threads](threads.md) | `ApiBaseUrl`, `AccessToken`, `UserId`, `RequestTimeoutSeconds`, `ContainerPollAttempts`, `ContainerPollIntervalSeconds` |
| `linkedin` | [LinkedIn](linkedin.md) | `ApiBaseUrl`, `ApiVersion`, `AccessToken`, `AuthorUrn`, `RequestTimeoutSeconds` |
| `meta` | [Meta](meta.md) | `ApiBaseUrl`, `ApiVersion` (default `v27.0`), `AccessToken`, `PageId` (digits only), `ReelUploadBaseUrl`, `ReelUploadViaFileUrl`, `ReelPollAttempts`, `ReelPollIntervalSeconds`, `RequestTimeoutSeconds`, `ReelUploadTimeoutSeconds`, `PhotoUploadMode` (`Auto`, `Url` or `Binary`), `MaxPhotoUploadBytes`, `PhotoUploadTimeoutSeconds`, `ReelSessionLifetimeHours` |
| `instagram` | [Meta](meta.md) | `ApiBaseUrl`, `ApiVersion` (default `v19.0`, validated), `AccessToken`, `IgUserId`, `RequestTimeoutSeconds`, `ContainerPollAttempts`, `ContainerPollIntervalSeconds` |
| `tiktok` | [TikTok](tiktok.md) | `ApiBaseUrl`, `AccessToken`, `OpenId`, `DefaultMode` (default `inbox`), `ChunkSizeBytes` (5 to 64 MiB), `IdempotencyKeyHonoured`, `RequestTimeoutSeconds`, `UploadTimeoutSeconds` |
| `x` | [X](x.md) | `ApiBaseUrl`, `BearerToken`, `RequestTimeoutSeconds` |
| `youtube` | [YouTube](youtube.md) | `ApiBaseUrl`, `AccessToken`, `PrivacyStatus`, `RequestTimeoutSeconds`, `UploadTimeoutSeconds` |

Numeric tuning keys are range-checked when the options are first used: a present but malformed or out-of-range value fails options validation with a message that names the key and never carries a credential; a key that is absent keeps its default. Timeouts accept 1 to 3600 seconds; the TikTok chunk size accepts 5 to 64 MiB. Each adapter page lists its keys, defaults and ranges. The configuration is host-owned: choose how tenant-specific accounts are resolved and how credential rotation works. The adapters must not accept an arbitrary endpoint or secret selected by an agent request.

## Media publishing

The Instagram Graph API flow requires a provider-fetchable media URL, so its adapter obtains a temporary public URL from Storage and fails with `public_url_unsupported` when there is none. A Facebook photo uses the public URL when the storage has one and otherwise uploads the bytes as multipart (`MetaOptions.PhotoUploadMode`, see [Meta](meta.md)). TikTok, YouTube and the Facebook Reel use upload flows. The Facebook, Instagram, TikTok and YouTube adapters read the media from the storage resolved for the `social-media` usage (the former name `channel-media` is a deprecated alias that is still read when no `social-media` preference or binding exists) and the tenant in `PublishableContent.TenantId` (through `IStorageUsageResolver`, not a bare `IObjectStorage`); content without a tenant fails with `tenant_required`, and a key that does not exist in that tenant's storage fails with `asset_not_found`. `PublishableContent` carries media keys and content type but not dimensions or duration, so the Instagram, TikTok and YouTube validators cannot reject every network-specific aspect-ratio or duration constraint in advance. Treat provider responses as authoritative and surface rejected uploads to the caller. See [Storage integration](../storage/channel-integration.md) for the usage and its alias.

**Publishing idempotency.** Every adapter requires an explicit, nonblank `PublishableContent.IdempotencyKey` and fails with the non-retryable `missing_idempotency_key` ("An idempotency key is required and must be unique per intended post.") when it is `null`, empty or whitespace, before any storage, credential or network call (the check runs after `unsupported_channel` and metadata validation). No key is derived from the caption or the media: a caller passes a key that is unique per intended post and identical on every retry of that post. The shared rule is `IdempotencyKeyRequirement` in `Lari.AI.Social`. TikTok and YouTube send `Idempotency-Key`; LinkedIn and X send the client-defined `X-Lari-Idempotency-Key`; the Facebook feed request and the Instagram calls send no key. TikTok and YouTube HTTP tests assert their headers; LinkedIn and X tests verify that the adapter forwards the key unchanged but do not assert the HTTP header. No test or implementation here establishes provider-side deduplication: see [Publish failures, Retry-After and reconciliation](#publish-failures-retry-after-and-reconciliation) for what each platform really supports. The default Instagram container and Facebook Reel session stores are also process-local, so hosts that need retry safety across restarts or replicas must supply durable stores. The Email sender applies the same rule to its sends (see [Email](../channels/email.md)); WhatsApp does not read the key and keeps its own outbox deduplication.

Every social `Add...` method (`AddMeta`, `AddInstagram`, `AddTikTok`, `AddYouTube`, `AddLinkedIn`, `AddX`, `AddThreads`) registers its status adapter through `AddContentPublishingStatusAdapter<TAdapter>()`, which also registers `CompositeContentPublishingStatusResolver` as `IContentPublishingStatusResolver` once, so reconciliation jobs can ask the resolver for any added network; a network that no added package supports answers `Unknown` with `status_not_configured`. A resolver the host registers itself is kept.

Status reconciliation (`IContentPublishingStatusAdapter`) takes the tenant from `PublishingStatusRequest.TenantId`. A `tenantId` key in `PlatformMetadata` is caller data and is ignored, so metadata cannot select another tenant's social account credential. A request that names an account (`socialAccountId`, or the deprecated `channelAccountId`) but has no `TenantId` answers `channel_account_not_authorized`, an error code that is unchanged from before the family split: callers that reconcile account-routed publishes must pass the tenant.

`PublishingStatusSnapshot.PermalinkUrl` is optional: the public address of the post when the platform gives it, `null` otherwise. Instagram asks for the `permalink` field of the media, Facebook for `permalink_url` of the post, and YouTube builds `https://www.youtube.com/watch?v={videoId}` once the upload status is `processed` (a video that is only `uploaded` is `Processing` and has no permalink yet).

A refused status credential (HTTP 401 or 403) is `Unknown` for the X, LinkedIn, Instagram and Facebook adapters, with the HTTP status as `ErrorCode`: the answer is about the credential, not about the post, so a reconciliation job must not turn it into a failed post. A Facebook lookup that Graph rejects with error code 190 or 10 on another status (such as 400) stays `Failed`. TikTok stays `null`: the publish status API returns only the status, a failure reason and, for public posts, a numeric post id, and no share URL. LinkedIn and X also stay `null`. Callers must not assume a value, and a `null` does not mean the post is missing.

## Publish failures, Retry-After and reconciliation

A failed publish is a `PublishResult` with `IsSuccess` false. Besides `ErrorCode`, `ErrorDescription` and `Retryable`, it carries four optional members that default to `null`, so a host written before they existed keeps working:

| Member | Meaning |
| --- | --- |
| `ErrorKind` | The uniform class of an HTTP or transport failure: `rate_limited`, `unauthorized`, `forbidden`, `invalid_request`, `server_error`, `transport_error` or `outcome_unknown` (`PublishErrorKinds`). `null` for a validation or configuration failure such as `empty_caption`. Read this instead of matching platform codes. |
| `RetryAfter` | A `TimeSpan`: the wait the platform asked for in `Retry-After`, sent as seconds or as an HTTP date (a date in the past is zero). `null` when the header is absent. X also documents `x-rate-limit-reset` (Unix seconds); the X adapter reads it when `Retry-After` is missing. |
| `HttpStatus` | The status of the failing response, or `null` when there was none. |
| `ReconciliationId` | An identifier the platform returned before the failure. Pass it as `PublishingStatusRequest.ExternalPostId` to learn whether the post exists. `null` when the platform returned none; the description then says that the post has to be looked up on the account. It is never a post id to store as published. |

`ErrorCode` stays as specific as the adapter can make it: it is the uniform code (`rate_limited`) when the failure is only an HTTP status, and a platform code (`facebook_rate_limited`, `rate_limit_exceeded`, `x_outcome_unknown`) when the adapter knows one. A failure that is only an HTTP status carries the uniform code, `HttpStatus` holds the number, and the description keeps the status text as `HTTP 429: ...`. The code of an unknown outcome keeps its per-platform name (`facebook_outcome_unknown`); its `ErrorKind` is `outcome_unknown`.

The mapping is implemented once, in `PublishFailures` (`Lari.AI.Social.Application`), and used by the adapters:

| Situation | `ErrorKind` | `Retryable` |
| --- | --- | --- |
| HTTP 429 | `rate_limited` | true; `RetryAfter` when the header is present |
| HTTP 401 | `unauthorized` | false (the host refreshes the token) |
| HTTP 403 | `forbidden` | false |
| Any other 4xx, and a 3xx (a redirect is never followed) | `invalid_request` | false |
| HTTP 408 or 5xx | `server_error` | true only where a repeat cannot create a second post (see the table below); false otherwise, and the post may exist |
| The connection never opened (name resolution, connect, TLS, proxy tunnel), or a step that creates nothing timed out | `transport_error` | true: nothing was posted |
| Timeout or transport failure after the request left, or a success answer without a usable id | `outcome_unknown` | false, never retried blindly |

Where a 5xx is retryable: TikTok (as before), the YouTube upload session start, and the Instagram container create and status reads. It is not retryable for X, LinkedIn, the Facebook feed, photo and Reel calls, the YouTube video `PUT` and the Instagram `media_publish`, because those writes may have been applied and no platform is documented to deduplicate. Facebook and Instagram also map the Graph error codes (`190`, `10`, `200` to `299`, `4`, `17`, `32`, `613`, `100`), which Graph usually answers with HTTP 400: the kind follows the Graph code, not the status.

**Reconciliation.** When the outcome is unknown the host reads the status before anything else. Each adapter returns the identifier that the platform gave it, and says so when it has none:

| Adapter | `ReconciliationId` on an unknown outcome | Status read |
| --- | --- | --- |
| Facebook feed, link and photo post | None: the post id comes only in the response, and the Graph API offers no lookup by a client reference | List the Page's recent posts |
| Facebook Reel | The `video_id` of the start phase, when the finish request is lost, answers 5xx or does not confirm | `MetaPublishingStatusAdapter` with `facebook.format = reel` |
| Instagram | None. The container id exists, but the status adapter reads a `FINISHED` container as published, so it cannot tell a ready container from a published one | List the account's recent media |
| LinkedIn | None: the post id is in the `x-restli-id` response header | List the author's recent posts |
| X | None | Look at the account's timeline |
| YouTube | None: the video id is in the final upload response; the upload session address is not an identifier and carries the upload authority | List the channel's uploads |
| TikTok | The publish id, when the init succeeded and the video upload then failed (a chunk timeout, status or transport error); none when the init answer itself was lost | `TikTokPublishingStatusAdapter` |

**Idempotency, per platform.** The key is required by every adapter, but no platform here is documented to deduplicate by it; the live suites report the observed `same-key-twice` behavior. What each adapter really does with the key:

| Platform | Sent upstream | What prevents a second post |
| --- | --- | --- |
| Facebook feed and photo | Nothing. The Graph API documents no idempotency header for Page feed posts, so none is sent and none is claimed | Nothing in the library: the key is local, so keep a ledger and reconcile |
| Facebook Reel | Nothing | The Reel session store maps tenant, Page and key to the `video_id`, so a retry reuses the upload; the default store is process-local |
| Instagram | Nothing | The container store maps tenant and key to the container, and a `PUBLISHED` container is refused; process-local by default |
| X, LinkedIn | `X-Lari-Idempotency-Key`, a client-defined header | Nothing documented by the platform |
| YouTube, TikTok | `Idempotency-Key` | Nothing documented by the platform; `TikTokOptions.IdempotencyKeyHonoured` (default false) is the switch for a host that confirmed it for TikTok |

The [social publishing pipeline example](../examples/social-publisher.md) shows a runner that follows these rules: it retries only what `Retryable` allows, waits `RetryAfter`, reads the status of a `ReconciliationId` before retrying, asks a locator only when the result carries none, and uses its ledger as the single protection against a duplicate.

## Platform metadata

`PublishableContent.PlatformMetadata` carries the per-post network fields, for example `socialAccountId`, `tiktok.mode` or `youtube.privacy_status`. An adapter ignores a key it does not know. The key table, the typed reader and the validator extension point for adapter authors are in [Platform metadata and validators](platform-metadata.md).

## Tests and external setup

The [social publishing pipeline example](../examples/social-publisher.md) runs all five adapters offline against a loopback fake, with retries, reconciliation, scheduling and status polling; it does not call a provider.

The default Social test suites use fake provider clients and HTTP handlers (including the shared `FakeHttpMessageHandler` of `Lari.AI.Testing.Http`; see "Testing a provider" in [providers](../providers/index.md)); they do not need provider credentials or send live posts. The Meta package (Facebook Page and Instagram) has opt-in live contract suites that are skipped unless explicitly enabled and publish only unpublished, scheduled-and-deleted or draft content on a Page (see the [live provider tests runbook](../operations/live-provider-tests.md#meta-facebook-page-suite)); the X and LinkedIn packages have the same kind of suites (publishing needs an explicit `ALLOW_PUBLIC_POST` confirmation, the posts are deleted afterwards; see the [X](../operations/live-provider-tests.md#x-suite) and [LinkedIn](../operations/live-provider-tests.md#linkedin-suite) runbook sections); the TikTok (inbox drafts and private direct posts only) and YouTube (one private video, deleted afterwards) packages have them too (see the [TikTok](../operations/live-provider-tests.md#tiktok-suite) and [YouTube](../operations/live-provider-tests.md#youtube-suite) runbook sections). Before enabling a real adapter, configure the provider application, scopes, callback URLs and account permissions outside this repository. Review provider API versions and upload limits when upgrading the adapter.

## Related documentation

[Channels versus Social](channels-versus-social.md), [Platform metadata and validators](platform-metadata.md), [Channels](../channels/index.md), [Storage integration](../storage/channel-integration.md), [package inventory](../packages/index.md).
