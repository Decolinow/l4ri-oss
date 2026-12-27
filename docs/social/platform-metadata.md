← [Social](index.md) · [Documentation home](../README.md)

# Platform metadata and validators

`PublishableContent.PlatformMetadata` carries the per-post network fields. The key names are constants in `PlatformMetadataKeys` (`Lari.AI.Social.Domain`) and the typed reads are in `PlatformMetadataReader` (`Lari.AI.Social.Application`). Values are strings: `true` / `false`, invariant integers, comma-separated lists and ISO 8601 instants. **An adapter ignores a key it does not know and never rejects it**, so a newer caller keeps working against an older adapter; the product that sends the keys validates them. A tenant id is never read from metadata.

## Social account key

The selected account is `socialAccountId` (`PlatformMetadataKeys.AccountId`). The former name `channelAccountId` (`PlatformMetadataKeys.LegacyAccountId`) is a deprecated alias that is still read, so existing callers and stored metadata keep working. Read the account with `PlatformMetadataReader.GetAccountId(metadata)`, which returns the trimmed `socialAccountId` when it is present and not blank, otherwise the trimmed `channelAccountId`, otherwise null; `socialAccountId` wins when both are present. `HasAccountKey(metadata)` is true when either key is present, even blank, which is how the status adapters detect that account routing was requested. Do not read the key constants directly: a direct lookup of `socialAccountId` misses entries stored under the old name, and an architecture test rejects it inside the Social packages. Write `socialAccountId` in new code. An adapter build that predates the alias ignores `socialAccountId`, so upgrade the adapters before callers start sending it.

## Validators

The rules of one network are an `IPlatformMetadataValidator` (`Lari.AI.Social.Application`): a lower-case `Network` id and `Validate(metadata, issues)`, which looks only at the keys of its own network and ignores all others, so one metadata bag can be sent to several networks. An adapter package ships its validator and registers it from its `Add...` method with `AddPlatformMetadataValidation()` (the `PlatformMetadataValidatorRegistry`, added once) and `AddPlatformMetadataValidator<T>()` (one validator, added once); both are safe to call twice, in any order. The registry validates a network by id (trimmed, ignoring case). A network without a validator is valid, and two validators for the same network make the registry constructor throw `InvalidOperationException` naming the network, so the mistake fails when the host is built. An adapter validates its own network directly and does not need the registry, which exists for hosts that validate before choosing an adapter. Today `facebook` (`FacebookMetadataValidator` in `Lari.AI.Social.Meta`) has rules; the other networks keep validating in their adapters.

## Keys

| Key | Network | Value | Meaning |
| --- | --- | --- | --- |
| `meta.schema` | all | integer | Version of the metadata contract. |
| `content.synthetic` | all | `true` / `false` | The content is AI-generated; a product maps it to the platform keys below. |
| `content.commercial` | all | `true` / `false` | The content is commercial. |
| `socialAccountId` | all | string | Social account used to resolve the credential. The former name `channelAccountId` is a deprecated alias that is still read when `socialAccountId` is absent or blank; `socialAccountId` wins when both are present. Read the value with `PlatformMetadataReader.GetAccountId`, not with the key constants. |
| `externalAccountId` | all | string | Account identifier at the platform. |
| `disclosureTag` | all | string | Disclosure tag of a sponsored post. |
| `tiktok.mode` | TikTok | `inbox` (default) / `direct` | Upload to the creator's inbox as a draft, or post directly. The default comes from `Modules:tiktok:DefaultMode`. |
| `tiktok.video_duration_sec` | TikTok | integer | Video length in whole seconds; checked against the creator maximum before upload (`video_too_long`). |
| `tiktok.privacy_level` | TikTok | string, for example `SELF_ONLY` | Required in direct mode; there is no default on purpose. |
| `tiktok.disable_comment`, `tiktok.disable_duet`, `tiktok.disable_stitch` | TikTok | boolean | Interaction switches, sent only when present. |
| `tiktok.brand_content`, `tiktok.brand_organic` | TikTok | boolean | Commercial-content toggles. |
| `tiktok.is_aigc` | TikTok | boolean | AI-generated content label. |
| `tiktok.cover_ms` | TikTok | integer | Cover frame, in milliseconds. |
| `instagram.is_ai_generated` | Instagram | boolean | AI-generated label. |
| `instagram.share_to_feed` | Instagram | boolean | Show a reel in the feed too. |
| `instagram.cover_asset_key` | Instagram | storage key | Cover of a reel; must have a public URL. Ignored for an image. |
| `instagram.paid_partnership` | Instagram | boolean | Paid partnership label. |
| `instagram.sponsor_ids` | Instagram | list, at most two | Branded content sponsor ids. |
| `facebook.format` | Facebook | `text` / `photo` / `link` / `reel` / `video` | Picks the publish flow. Any other value fails with `invalid_facebook_format` before a network call. |
| `facebook.publish_mode` | Facebook | `published` (default) / `unpublished` | `unpublished` creates a post with `published=false`, or a Reel as `DRAFT`. |
| `facebook.link` | Facebook | absolute http(s) URL | The link of a `link` post. Required by the `link` format and rejected with the other formats. |
| `facebook.is_ai_generated` | Facebook | boolean | AI label. A Reel sends `is_ai_generated`; `true` on a text, link or photo post fails with `facebook_ai_label_not_supported` (no documented field), `false` sends nothing there. |
| `facebook.title` | Facebook | string | Optional Reel title. |
| `facebook.scheduled_publish_at` | Facebook | ISO 8601 instant | Native scheduling of a text, link, photo or Reel post (wins over `PublishableContent.ScheduledFor`). Must be in the future (`facebook_schedule_in_past`), cannot be combined with `unpublished` (`facebook_schedule_conflicts_with_unpublished`); a non-ISO value fails with `invalid_facebook_scheduled_publish_at`. The accepted window is to be confirmed in the live run. |
| `facebook.branded_sponsor_id` | Facebook | digits, 1 to 32 | Branded content sponsor Page id. A photo sends `sponsor_id`; the other formats fail with `facebook_branded_content_not_supported`. A non-digit value fails with `invalid_facebook_branded_sponsor_id`. Eligibility depends on the Page and is not checked against the live service. |
| `youtube.privacy_status` | YouTube | `private` / `unlisted` / `public` | Overrides the host default. |
| `youtube.contains_synthetic_media` | YouTube | boolean | Altered or synthetic content declaration. |
| `youtube.made_for_kids` | YouTube | boolean | Required; the upload fails without it. |
| `youtube.paid_placement` | YouTube | boolean | Paid product placement. |
| `youtube.title` | YouTube | string | Explicit title; otherwise one is derived from the caption. |
| `youtube.category_id` | YouTube | string | Category id. |
| `youtube.tags` | YouTube | list | Tags. |
| `youtube.publish_at` | YouTube | ISO 8601 | Scheduled publication; requires `private` privacy. |

## Related documentation

[Social packages](index.md), [Channels versus Social](channels-versus-social.md).
