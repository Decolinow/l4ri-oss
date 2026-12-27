← [Documentation home](../README.md)

# Storage — object storage capability

**Capability:** provider-agnostic object storage (put/get/delete/list,
byte[] and streamed) for applications that need to persist blobs. **Project
family:** `Lari.AI.Storage` (file contracts + resolver + registry + the in-memory preference store; the preference port itself is `IStoragePreferenceStore` in `Lari.AI.Core`) plus one adapter project per provider
(`Lari.AI.Storage.Local`, `Lari.AI.Storage.Aws.S3`,
`Lari.AI.Storage.Google.Gcs`, `Lari.AI.Storage.Azure.Blob`). **Dependency
rule:** `Lari.AI.Storage` handles files only and references only Core; persistence adapters do not reference it. Adapters depend on `Lari.AI.Storage` (for `IObjectStorage`), `Lari.AI.Core`
(for the module descriptor types) and the provider's own SDK; consumers depend
on the shared contract and `IStorageUsageResolver`, never a concrete adapter
directly.

| Package | Registration | Module id | Required settings |
| --- | --- | --- | --- |
| `Lari.AI.Storage` | `AddLariStorage()` (called by every adapter's `Add*`) | none | none |
| `Lari.AI.Storage.Local` | `AddLariStorageLocal(configuration)` | `storage-local` | `RootPath` (default `data/storage`) |
| `Lari.AI.Storage.Aws.S3` | `AddLariStorageAwsS3(configuration)` | `aws-s3` | `Bucket` |
| `Lari.AI.Storage.Google.Gcs` | `AddLariStorageGcpGcs(configuration)` | `gcp-gcs` | `Bucket` |
| `Lari.AI.Storage.Azure.Blob` | `AddLariStorageAzureBlob(configuration)` | `azure-blob` | `Container`, `ConnectionString` |

The provider-specific keys, defaults and secret flags are in
[Providers](providers.md). The settings are operator-managed in host configuration: the
admin API and UI show them read-only, and tenants only enable modules and choose a
provider per usage.

## Scope: file storage only

CLI run artifacts keep this boundary: their bytes live in the host's file store (`IAgentFileStore`, short-lived by default), and their metadata and access records are persistence records behind the Core port `IRunArtifactStore`, which the persistence packages implement without referencing `Lari.AI.Storage`. Artifact content stays on the workspace volume and is not moved to an `IObjectStorage` usage; see [CLI agents, Artifacts](../runtime/cli-agents.md#artifacts).


Storage is file and object storage. Its providers are always file or object stores: the local disk, Amazon S3, Google Cloud Storage and Azure Blob Storage. There is no database-backed provider (no blob column, GridFS or similar) and the framework adds none. Structured records, settings and tenant preferences are stored by the persistence packages (MongoDB, PostgreSQL, Redis) behind Core ports, and `Lari.AI.Storage` and its adapters never hold them. Persistence packages do not depend on `Lari.AI.Storage`.

## Why a resolver instead of injecting a provider directly

A consumer never takes a dependency on `LocalFileObjectStorage` or
`S3ObjectStorage` — it asks `IStorageUsageResolver` to resolve a **usage**
(e.g. `social-media`) for the current tenant, and gets back whichever
`IObjectStorage` the host (or the tenant) has configured for that usage. This
keeps consumers provider-agnostic and lets a host re-bind a usage to a
different provider without touching consumer code.

## Pages in this section

- [Contracts & Resolution](contracts-and-resolution.md) — `IObjectStorage`,
  `StoredObject`, `StorageKeyValidator`, `IStorageProviderRegistry`,
  `StorageUsageResolver`'s full precedence chain (tenant preference → host
  binding → host default → gate)
- [Providers](providers.md) — `storage-local`, `aws-s3`, `gcp-gcs`,
  `azure-blob`: config keys, streaming behavior, key/metadata mapping per
  provider
- [Channel Integration](channel-integration.md) — media downloads and the
  optional blob-backed WhatsApp inbox/outbox/processed-event stores
- [User media store](user-media.md) — `IUserMediaStore`: owner-only, expiring user files in the `user-media` usage, quota, `Range`, short access grants
- [Admin and Tenant Preferences](admin-and-preferences.md) — per-tenant usage
  overrides, the admin API, and the shared web panel

## DI registration

```csharp
// Lari.AI.Storage — always required
services.AddLariStorage();

// One or more provider adapters — each self-registers a ModuleDescriptor
// (ModuleCategory.Storage) and its IObjectStorage singleton
services.AddLariStorageLocal(configuration);
services.AddLariStorageAwsS3(configuration);
services.AddLariStorageGcpGcs(configuration);
services.AddLariStorageAzureBlob(configuration);
```

Each provider registers its module descriptor with dependency injection. A
host can apply its own module and tenant policy before resolving a provider.

## Capability status

Implemented adapters: `storage-local`, `aws-s3`, `gcp-gcs`, and `azure-blob`.
Their stream behavior and provider-specific configuration are documented in
[Providers](providers.md). Tenant preferences use an in-memory default store;
hosts that need preferences to survive restarts register
`AddLariMongoStoragePreferenceStore()` or `AddLariPostgresStoragePreferenceStore()`
(see [Admin and tenant preferences](admin-and-preferences.md#preference-store)),
or their own durable `IStoragePreferenceStore`. WhatsApp can opt into blob-backed
inbox/outbox/processed-event stores; see [Channel Integration](channel-integration.md)
for the single-writer and scaling limits.

Provider settings are read from host configuration when the adapter is
registered; tenants select a provider per usage but do not edit its bucket,
container or directory (see [Providers](providers.md#storage-adapters-and-configuration-scope)).
Storage has no size or object-count quota of its own; limits are those of the
backing service.

## Verification status

Contract tests run against an in-memory double and, when an emulator is
reachable, S3Mock, fake-gcs-server and Azurite. The real cloud services have not
been exercised from this repository; details are in
[Providers](providers.md#verification-status).

## See also

- [Lari.AI README](../../README.md) — framework overview and examples
- [Package inventory](../packages/index.md) and [Modules](../modules/index.md)
