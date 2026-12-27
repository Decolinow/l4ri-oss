← [Social](index.md) · [Documentation home](../README.md)

# Channels versus Social

Lari.AI keeps two families that are easy to confuse because both talk to outside services. A **Channel** is a native communication integration, or a message path between functions of the library. **Social** is publishing to a public social network account and reading the publication status back. They have separate contract packages, separate adapter packages, a separate module category and separate documentation, and neither family references the other.

## Definitions

| Concept | Meaning | Direction and shape | Examples |
| --- | --- | --- | --- |
| **Channel** | A native technological or communication integration, and the messaging between functions of the library. It carries a message to or from a person or a service and is bridged into agent runs. | Conversation, inbound event, outbound message, status of a message, handoff to a human, pricing of a message. A message has a recipient or a conversation and a body. | WhatsApp, Email, gRPC execution endpoints, human handoff |
| **Social** | Publishing content to a public social network account and reading the status of that publication. | Publish and read back. A publication has media, a caption, an optional schedule and no single recipient. It is addressed to an account, not to a person. | Facebook Page, Instagram, TikTok, YouTube, LinkedIn, Threads, X |

`PublishableContent` says it in its own comment: a publish is deliberately distinct from `OutboundChannelMessage`. The split makes that distinction structural.

## What belongs where

| Channels (`Lari.AI.Channels*`) | Social (`Lari.AI.Social*`) |
| --- | --- |
| `ChannelConversation`, `ChannelMessageType`, `ChannelMessageStatus`, `ChannelAttachment`, `ChannelInteractiveButton`, `ChannelStatusUpdate`, `InboundChannelEvent`, `InboundChannelMessage`, `OutboundChannelMessage`, `OutboundSendResult`, `MessagePricingDecision` | `PublishableContent`, `PublishResult`, `PublishingRemoteStatus`, `PublishingStatusRequest`, `PublishingStatusSnapshot`, `SocialAccountReference`, `SocialAccountCredential`, `PlatformMetadataKeys` |
| `IChannelInboundNormalizer`, `IChannelOutboundAdapter`, `IChannelOutboundSender`, `IChannelConversationResolver`, `IChannelActivityObserver`, `IChannelPricingPolicy`, `IHumanHandoffService` | `IContentPublisher`, `IContentPublishingAdapter`, `IContentPublishingStatusAdapter`, `IContentPublishingStatusResolver`, `ISocialAccountResolver`, `ISocialAccountCredentialResolver`, `IPlatformMetadataValidator` |
| `CompositeChannelOutboundSender` | `CompositeContentPublisher`, `CompositeContentPublishingStatusResolver`, `AddContentPublishingStatusAdapter`, the metadata validator registry |
| Adapters `Lari.AI.Channels.WhatsApp`, `.Email`, `.Grpc` | Adapters `Lari.AI.Social.Meta` (Facebook Page and Instagram), `.TikTok`, `.YouTube`, `.LinkedIn`, `.Threads`, `.X` |
| Module category `Channels`: module ids `whatsapp`, `email`, `grpc` | Module category `Social`: module ids `meta`, `instagram`, `tiktok`, `youtube`, `linkedin`, `threads`, `x` |

Shared helpers that both families need belong to **Core**, never to one family: the bounded outbound HTTP helper (`Lari.AI.Core.Shared.Http.OutboundHttp`) and the stable idempotency digest (`Lari.AI.Core.Shared.Idempotency.StableIdempotencyKey`). Email uses both, and every Social adapter uses the HTTP helper, so putting them in a family package would force the other family to depend on it.

## Decision rule for a new integration

Ask in order and stop at the first yes:

1. Does the integration publish content to a public account on a network and read back the publication status (a post, a video, a reel)? It is **Social**.
2. Does it carry a message to or from a person or another service inside a conversation, or bridge an inbound request into an agent run? It is a **Channel**.
3. Does a network offer both (for example a platform with direct messages and public posts)? Build two adapters in two packages, one per family. Neither package references the other. If both need the same HTTP client logic, that logic goes to Core.
4. Is it neither (storage, model provider, streaming sink)? It belongs to its own family, not to either of these.

## Dependency rule

- `Lari.AI.Social` references only `Lari.AI.Core`. `Lari.AI.Social.*` adapters reference only `Lari.AI.Core`, `Lari.AI.Social` and `Lari.AI.Storage`.
- `Lari.AI.Channels` references only `Lari.AI.Core`. `Lari.AI.Channels.*` adapters reference only `Lari.AI.Core`, `Lari.AI.Channels` and `Lari.AI.Storage`.
- No Social project references a Channels project and no Channels project references a Social project, as a project reference, a package reference or a `using`.
- Neither family is referenced by `Lari.AI.Runtime`.
- A product or host may reference both families. That is composition, not a dependency between them.

`ChannelSocialBoundaryTests` and `ProjectDependencyTests` in `Lari/Lari.AI.Architecture.Tests` enforce these rules; see the [architecture](../ARCHITECTURE.md#social-boundary).

## Naming rules

| Subject | Channels | Social |
| --- | --- | --- |
| Contracts package and namespace | `Lari.AI.Channels` | `Lari.AI.Social` |
| Adapter package, project, folder and namespace | `Lari.AI.Channels.<Name>` | `Lari.AI.Social.<Network>` |
| Type names | may contain `Channel` | must not contain `Channel`; use `Social`, `Publishing` or `Network` |
| Module category (`ModuleCategory`) | `Channels` | `Social` |
| Module id and configuration | unchanged lower-case ids and `Modules:{id}:*` | unchanged lower-case ids and `Modules:{id}:*` |
| Documentation folder | `docs/channels/` | `docs/social/` |
| Storage usage | `channel-media` (WhatsApp) | `social-media` |
| Metadata key | not applicable | `socialAccountId` |

The former names `channel-media` (as a Social storage usage) and `channelAccountId` are deprecated aliases that are still read; see [Platform metadata](platform-metadata.md#social-account-key) and [Storage integration](../storage/channel-integration.md).

## Related documentation

[Social packages](index.md), [Channels](../channels/index.md), [Architecture](../ARCHITECTURE.md), [Package inventory](../packages/index.md).
