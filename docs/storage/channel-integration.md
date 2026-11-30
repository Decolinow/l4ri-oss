← [Storage](index.md) · [Documentation home](../README.md)

# Channel integration

The WhatsApp channel uses object storage for media and, optionally, durable
inbox/outbox state. The publishing adapters of the [Social family](../social/index.md)
also read their media through a storage usage, described below. Both integrations resolve a storage **usage** through
`IStorageUsageResolver`; channel code does not depend on a concrete provider.

## Media downloads (`channel-media`)

`WhatsAppMediaDownloader` resolves the `channel-media` usage (`StorageUsages.ChannelMedia`) for the current
tenant and stores downloaded media under the key `lari-media/<guid>` (a colon is not allowed in a `storage-local` key); the
attachment keeps the internal reference `lari-media:<guid>`. It does not retain or expose the temporary media URL returned by
Meta. This is the pattern for channel features that need opaque blob storage:
resolve by usage, then use `IObjectStorage`.

The Facebook Page, Instagram, TikTok and YouTube publishing adapters (Social, not
Channels) use the `social-media` usage (`StorageUsages.SocialMedia`) to read the media
they publish, for the tenant in
`PublishableContent.TenantId` (a publish without a tenant fails with
`tenant_required`). They take `IStorageUsageResolver`, never a bare
`IObjectStorage`, so one tenant's publish cannot read another tenant's storage.

**Deprecated name.** Before 0.1.0-beta-01 the publishing adapters used `channel-media`.
That name is still honored for them: when no `social-media` tenant preference or host
binding exists, the resolver reads a stored `channel-media` preference or a
`Modules:storage:Bindings:channel-media` (or `ChannelMedia`) binding, so no data
migration or host configuration change is needed. Write and document `social-media`
for new settings. The alias is one way: WhatsApp resolving `channel-media` never reads
`social-media`. See [precedence](contracts-and-resolution.md#istorageusageresolver-and-resolution-precedence).

## Blob-backed channel stores (`channel-store`)

The WhatsApp inbox, outbox, and processed-event stores use in-memory
implementations by default. Set `Modules:whatsapp:StoreMode=blob` (or
`WHATSAPP_STORE_MODE=blob`) to use the blob-backed implementations. They
resolve `channel-store` through `WhatsAppBlobStorageAccessor` and persist their
state in the configured object storage provider.

| Store | Key pattern |
| --- | --- |
| Inbox | `whatsapp/inbox/<payloadHash>.json` |
| Outbox | `whatsapp/outbox/<id:N>.json` |
| Processed events | `whatsapp/processed-events/<sha256(eventKey)>.json` |

The processed-event key is hashed because event identifiers contain `:` and
the local filesystem provider rejects that character in path segments.

## Operational limits

The entity state is persisted, but inbox in-flight claims remain in process
memory. A process crash can make an unprocessed item eligible again; it does
not create a durable distributed lease. The blob-backed stores serialize
mutations only within each store instance and rely on a **single writer** per
store. `IObjectStorage` has no compare-and-swap operation for coordinating
multiple worker processes.

The outbox and related operations list and scan entries under a prefix rather
than querying an index. These scans are intended for modest WhatsApp workloads,
not high-cardinality queues. Choose a durable database-backed implementation
before running multiple writers or scaling the queue substantially.

The blob-store contract tests use `storage-local` with a temporary directory,
so they do not require an emulator or network service.

## See also

- [Contracts and Resolution](contracts-and-resolution.md) — usage resolution and provider gating
- [Providers](providers.md) — object-storage provider behavior
- [Admin and Preferences](admin-and-preferences.md) — tenant-specific usage overrides
