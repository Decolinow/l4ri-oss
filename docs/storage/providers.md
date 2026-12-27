← [Storage](index.md) · [Documentation home](../README.md)

# Providers

Every provider adapter implements [`IObjectStorage`](contracts-and-resolution.md#iobjectstorage),
validates keys through the shared
[`StorageKeyValidator`](contracts-and-resolution.md#storagekeyvalidator), and
self-registers a `ModuleDescriptor(ModuleCategory.Storage, ...)` so
[`StorageUsageResolver`](contracts-and-resolution.md#istorageusageresolver-and-resolution-precedence)
gating works identically across all four.

Every `ModuleParameterDefinition` below reads from
`Modules:storage:{provider}:{Parameter}` first, where `{provider}` is the
module id without a `storage-` prefix (`local`, `aws-s3`, `gcp-gcs`,
`azure-blob`), falling back to an
`ENV_VAR` form — see each table's "Env fallback" column.

## Storage adapters and configuration scope

Each `AddLariStorage*` call reads these values
once, at registration, from host configuration and registers a singleton
options object and a singleton `IObjectStorage`
(see the `AddLariStorage*` extension in each adapter project). The operator
configures the storage providers in the host; the tenant only enables the
modules and chooses which registered provider serves each usage (see
[Admin and tenant preferences](admin-and-preferences.md)). Consequently every
parameter of the four storage descriptors is declared read-only:
`GET /api/admin/modules/{name}/parameters` shows the operator's value (secrets as
`****`, unset secrets as null) with `isHostPinned: true`, and
`PUT /api/admin/modules/{name}/parameters/{parameterName}` answers `409` and
stores nothing. A change to host configuration needs a restart.

The admin API resolves the same keys the adapters read: the canonical
`Modules:storage:{provider}:{Parameter}` (provider without the `storage-`
prefix: `local`, `aws-s3`, `gcp-gcs`, `azure-blob`) and the environment name
`STORAGE_{PROVIDER}_{PARAMETER}` (for example `STORAGE_AWS_S3_BUCKET`,
`STORAGE_AWS_S3_ACCESS_KEY_ID`). All four adapters read the environment name
through `IConfiguration`, so it works wherever the host's configuration includes
the environment provider (the default web host does).

Because the resolver now sees the cloud providers' host settings, a host that
sets every required parameter of `aws-s3` (`Bucket`), `gcp-gcs` (`Bucket`) or
`azure-blob` (`Container` and `ConnectionString`) gets that module enabled by
default for the bootstrap tenant, exactly as `storage-local` already is
(bootstrap default-enablement, only while the tenant has no stored enablement record for it); configuring the provider is the operator's opt-in.

## Storage layout: base path, tenant folder and the layout marker

Objects are stored as `<BasePath>/<tenant folder>/<key>`, with the parts left out when empty. Consumers keep logical keys
(`whatsapp/inbox/<id>`, `lari-media/<guid>`): `PutAsync` and `ListAsync` return keys without the prefix, so keys saved in
documents stay portable, and a signed URL contains the full key. One decorator class, `PrefixedObjectStorage`, is the only code
that prefixes keys. It is applied in two layers: the provider registry wraps each provider with its `BasePath`, and the usage
resolver wraps what it returns with the tenant folder, so two tenants writing the same key never read each other's object. A
production class outside the storage projects that took an `IObjectStorage` straight from the container would bypass both
layers; an architecture test (`StorageProvidersAreReachedThroughTheResolverTests`) fails when one does.

Host-level settings (read-only in the Modules screen; a restart applies a change):

| Key | Env fallback | Default | Meaning |
| --- | --- | --- | --- |
| `Modules:storage:local:BasePath` | `STORAGE_LOCAL_BASE_PATH` | empty | sub-folder of `RootPath` |
| `Modules:storage:aws-s3:BasePath` | `STORAGE_AWS_S3_BASE_PATH` | empty | key prefix in the bucket |
| `Modules:storage:azure-blob:BasePath` | `STORAGE_AZURE_BLOB_BASE_PATH` | empty | blob name prefix in the container |
| `Modules:storage:gcp-gcs:BasePath` | `STORAGE_GCP_GCS_BASE_PATH` | empty | object name prefix in the bucket |
| `Modules:storage:TenantPrefix` | `STORAGE_TENANT_PREFIX` | `auto` | `auto`, `true` or `false`, all providers |
| `Modules:storage:{provider}:IgnoreExistingObjects` | none | `false` | acknowledge that objects outside the layout are not Lari data (a shared bucket) |

A `BasePath` is relative, with segments separated by `/` (no leading slash, no empty segment, no `.` or `..`, no segment
ending in `.`), made of letters, digits, `.`, `_` and `-`, at most 200 characters; a trailing slash is trimmed. An invalid value
fails the start and names the setting.

**The tenant folder** is the lower-cased tenant id when that matches `^[a-z0-9_-][a-z0-9._-]{0,63}$`, does not end with `.` and is
not a name Windows reserves for a device (`con`, `prn`, `aux`, `nul`, `com1` to `com9`, `lpt1` to `lpt9`, with or without an
extension); otherwise it is `~` followed by the first 32 lower-case hex characters of the SHA-256 of the lower-cased id (a `~`
cannot appear in a literal id, so a hashed folder never collides with a literal one). The case is folded because the tenant stores
compare ids without case: one tenant never splits into two folders on a case-sensitive store, and two spellings never share one on a
case-insensitive file system. Moving data written under a capitalised tenant id, or under a reserved device name on a cloud
provider, means renaming its folder (or prefix) to the new name. `TenantPrefix=auto` means: on when the store is empty, and
what the layout marker says otherwise.

**The layout marker** `.lari-storage-layout.json` (`{ "schema": 1, "basePath": "lari/prod", "tenantPrefix": true }`) is stored at
`<BasePath>/` of each provider the host uses. It is hidden from listings and cannot be written through the storage port. At
start the API checks, for the default provider and every `Modules:storage:Bindings:*` provider (any other provider, such as one a
tenant chose, at its first use):

- marker present: the settings must agree with it, otherwise the start fails (a `TenantPrefix` of `auto` takes the marker's
  value);
- marker absent and the store empty: the marker is written (`auto` becomes `true`);
- marker absent and the store holds any object (inside the base path or not): the start fails, unless `TenantPrefix=false` with
  an empty `BasePath` (the old, unprefixed layout, kept knowingly) or `IgnoreExistingObjects=true` (a shared bucket).

The refusal names the first object found and the three ways out. **Lari does not move objects.** Either keep the old layout
(`BasePath` empty and `TenantPrefix=false`), move the objects yourself with the provider's own tools (`aws s3 mv --recursive`,
`azcopy`, `gcloud storage mv`, a file move) into `<BasePath>/<tenant folder>/` and restart, or declare that the objects are not
Lari data. Deleting the marker makes the guard evaluate the store again. The check costs one listing call of two keys per
provider and process. Object-store lifecycle rules (expiry) are set by the operator on the prefix; Lari does not manage bucket
policies.

### Every writer

| Writer | Where | Setting | Layout |
| --- | --- | --- | --- |
| `storage-local`, `aws-s3`, `azure-blob`, `gcp-gcs` providers | provider root or bucket | `Modules:storage:{provider}:*` | `BasePath` and the tenant folder, with the marker |
| WhatsApp inbox, outbox, processed events, media | provider, usages `channel-store`, `channel-media` | usage preference or binding | through the resolver; the media key is `lari-media/<guid>` (the attachment id stays `lari-media:<guid>`) |
| Generated media, social media | provider, usages `generated-media`, `social-media` | same | through the resolver |
| Agent workspace (files, large inputs, tool output, uploads) | local disk | `Agent:WorkspaceDirectory` | its own folder and volume; overlap check |
| CLI agent workspaces and sealed sessions | local disk | `Runtime:CliAgents:WorkspaceRoot` | overlap check |
| Data protection keys | local disk | `Lari:DataProtection:KeysPath` | overlap check |
| Tesseract language data | read only | `DataPath` | out of scope |
| S3 and GCS upload spool | `Path.GetTempPath()` | none | out of scope (temporary) |
| MongoDB backup CronJob | its own PVC | `mongodb.backup.*` | out of scope |

**Local disk folders that are not providers.** The reference API host checks at start that the agent workspace, the CLI
workspace root, the data protection keys folder and the `storage-local` folder (`RootPath` plus `BasePath`) are not equal to,
inside or a parent of one another; the failure names both settings. A workspace inside the storage root would mix temporary
files with durable objects and hide one volume behind the other; the Helm chart used to nest it that way and now mounts a
separate volume (see the [chart](../../helm/l4ri-app/README.md#storage-and-workspace-volumes)).

## `storage-local` (default)

Project: `Lari.AI.Storage.Local`. `StorageUsageResolver` chooses the name
`storage-local` by default, but the host must still register this adapter with
`AddLariStorageLocal` and enable its module for the tenant. Resolution fails if
the provider is not registered or enabled; it does not fall back silently.

| Parameter | Required | Secret | Default | Env fallback |
| --- | --- | --- | --- | --- |
| `RootPath` | Declared required; the default applies when no value is set | No | `data/storage` | `STORAGE_LOCAL_ROOT_PATH` (config key `Modules:storage:local:RootPath`) |
| `BasePath` | No | No | empty | `STORAGE_LOCAL_BASE_PATH` (see [Storage layout](#storage-layout-base-path-tenant-folder-and-the-layout-marker)) |

Maps keys directly to filesystem paths under `RootPath` (and `BasePath`, when set). **Keys become file names, so a key may not
contain `:`, `<`, `>`, `"`, `|`, `?` or `*`, end a segment with `.` or a space, or use a reserved Windows device name**; this
also holds on Linux, so a store moved between systems stays valid. A key like `lari-media:<guid>` is therefore rejected here:
the WhatsApp media downloader stores `lari-media/<guid>` (the attachment id keeps its `lari-media:<guid>` form). Sidecar metadata
(`ContentType`/`FileName`) is stored per-object; writes are atomic (unique
temp file + move) so concurrent writers to the same key don't corrupt each
other or leave phantom `.tmp` keys in `ListAsync`.

`TryGetPublicUrlAsync` always returns `null` — a single-process
disk store has no public serving endpoint by design.

```csharp
services.AddLariStorageLocal(configuration);
```

## `aws-s3`

Project: `Lari.AI.Storage.Aws.S3`. Also targets any S3-compatible endpoint
(MinIO, etc.) via `ServiceUrl` + `ForcePathStyle`.

| Parameter | Required | Secret | Default | Env fallback |
| --- | --- | --- | --- | --- |
| `Bucket` | Yes | No | — | `STORAGE_AWS_S3_BUCKET` |
| `Region` | No | No | — (ignored when `ServiceUrl` is set; a region id such as `us-east-1`, offered as a list in the console) | `STORAGE_AWS_S3_REGION` |
| `AccessKeyId` | No | Yes | — (omit both keys for the default AWS credential chain) | `STORAGE_AWS_S3_ACCESS_KEY_ID` |
| `SecretAccessKey` | No | Yes | — | `STORAGE_AWS_S3_SECRET_ACCESS_KEY` |
| `ServiceUrl` | No | No | — | `STORAGE_AWS_S3_SERVICE_URL` |
| `ForcePathStyle` | No | No | `false` | `STORAGE_AWS_S3_FORCE_PATH_STYLE` |
| `BasePath` | No | No | empty (key prefix in the bucket) | `STORAGE_AWS_S3_BASE_PATH` |
| `MaxBufferedReadBytes` | No | No | 268435456 (256 MiB) | `STORAGE_AWS_S3_MAX_BUFFERED_READ_BYTES` |
| `MaxListedKeys` | No | No | 1000000 | `STORAGE_AWS_S3_MAX_LISTED_KEYS` |

Streaming: `PutAsync(Stream, ...)` streams directly for seekable input, with
multipart upload via `TransferUtility` at ≥64 MiB. Non-seekable input is
spooled to a delete-on-close temporary file, then uploaded through the
seekable path; it is not buffered in memory. `OpenReadAsync` returns a live
wrapped SDK stream. `ContentType`/`FileName` round-trip via object metadata
(`x-amz-meta-lari-file-name`). The S3 bucket must already exist.

`TryGetPublicUrlAsync` always works — `GetPreSignedURLAsync` is a
local SigV4 signing computation using whichever credentials this provider
already has configured, no extra setup required.

```csharp
services.AddLariStorageAwsS3(configuration);
```

## `gcp-gcs`

Project: `Lari.AI.Storage.Google.Gcs`. Also targets `fake-gcs-server` via
`STORAGE_EMULATOR_HOST` (read directly from the process environment, not a
module parameter — set it before the host starts).

| Parameter | Required | Secret | Default | Env fallback |
| --- | --- | --- | --- | --- |
| `Bucket` | Yes | No | — | `STORAGE_GCP_GCS_BUCKET` |
| `ProjectId` | No | No | — | `STORAGE_GCP_GCS_PROJECT_ID` |
| `JsonCredentialsPath` | No | Yes | — (omit for Application Default Credentials) | `STORAGE_GCP_GCS_JSON_CREDENTIALS_PATH` |
| `BasePath` | No | No | empty (object name prefix in the bucket) | `STORAGE_GCP_GCS_BASE_PATH` |
| `MaxBufferedReadBytes` | No | No | 268435456 (256 MiB) | `STORAGE_GCP_GCS_MAX_BUFFERED_READ_BYTES` |
| `MaxListedKeys` | No | No | 1000000 | `STORAGE_GCP_GCS_MAX_LISTED_KEYS` |

Streaming: `PutAsync(Stream, ...)` streams directly via `UploadObjectAsync`,
no buffering. `OpenReadAsync` downloads to a bounded temp file first, then
returns a `FileStream` over it — bounded-memory but not a live/lazy stream
(a Google Cloud Storage client library limitation, not a `Lari.AI` choice).
`ContentType`/`FileName` round-trip via GCS object metadata. The bucket must
already exist.

`TryGetPublicUrlAsync` requires `JsonCredentialsPath` — signing a
URL needs an actual private key, which Application Default Credentials
generally cannot provide without IAM Credentials API impersonation (out of
scope). Without it, this provider returns `null` rather than throwing; a
tenant that needs public-URL-based publishing (e.g. Instagram organic) must
configure `JsonCredentialsPath` even if every other operation works fine
under ADC alone.

```csharp
services.AddLariStorageGcpGcs(configuration);
```

## `azure-blob`

Project: `Lari.AI.Storage.Azure.Blob`. Also targets Azurite (local Azure
Storage emulator) via `ConnectionString = "UseDevelopmentStorage=true"`.

| Parameter | Required | Secret | Default | Env fallback |
| --- | --- | --- | --- | --- |
| `Container` | Yes | No | — | `STORAGE_AZURE_BLOB_CONTAINER` |
| `ConnectionString` | Yes | Yes | — | `STORAGE_AZURE_BLOB_CONNECTION_STRING` |
| `BasePath` | No | No | empty (blob name prefix in the container) | `STORAGE_AZURE_BLOB_BASE_PATH` |
| `MaxBufferedReadBytes` | No | No | 268435456 (256 MiB) | `STORAGE_AZURE_BLOB_MAX_BUFFERED_READ_BYTES` |
| `MaxListedKeys` | No | No | 1000000 | `STORAGE_AZURE_BLOB_MAX_LISTED_KEYS` |

Streaming: `PutAsync(Stream, ...)` streams via `BlobClient.UploadAsync`, no
buffering — large objects stage block blobs as they're read. `OpenReadAsync`
returns the SDK's live streaming read. `ContentType`/`FileName` round-trip
via blob headers and blob metadata (`lari-file-name` key). The container is
auto-created on first use.

`TryGetPublicUrlAsync` works when the client holds a shared-key
credential (`BlobClient.CanGenerateSasUri`) — true for every
`ConnectionString` configuration this provider supports, including Azurite's
`UseDevelopmentStorage=true`; `GenerateSasUri` signs locally, no extra setup.

```csharp
services.AddLariStorageAzureBlob(configuration);
```

## Bounds of the cloud providers

`aws-s3`, `gcp-gcs` and `azure-blob` bound what one call holds in memory. `GetAsync` refuses an object over `MaxBufferedReadBytes` with an `InvalidOperationException` (`OpenReadAsync` streams any size), and `ListAsync` fails the same way when the listing holds more than `MaxListedKeys` keys; it never returns a part of it, and there is no paged listing on `IObjectStorage`. A list prefix must be a safe relative key, like every other key (`..` segments and rooted paths are refused). The two settings are read from host configuration (`Modules:storage:<module>:<name>`) at start and are not module parameters.

## Statistics capability

A provider may implement the optional `IObjectStorageStatistics` (`Lari.AI.Storage.Ports`): `GetStatisticsAsync(prefix, maxObjects)` returns the files and bytes under a prefix and whether it stopped at the cap, from the provider's own listing (a directory walk that skips the sidecar and temporary files for `storage-local`; the `ListObjectsV2` pages, the blob listing and the object listing with the size each entry carries for `aws-s3`, `azure-blob` and `gcp-gcs`), never one call per key. It is a separate interface, not a member of `IObjectStorage`: a provider that cannot list sizes cheaply reports "not supported" on the Storage and health view instead of failing. The registry wraps each provider in the base-path decorator, which forwards the capability under the base path and does not count the layout marker. The view reports object storage per provider, with the usages that resolve to it by the host definition, because a per-usage figure needs a key prefix per usage.

## Verification status

- **Unit and contract:** all four adapters and the `InMemoryObjectStorage` test
  double run the shared contract suite described below.
- **Integration (emulators):** `Lari.AI.Storage.Integration.Tests` runs the same
  suite against S3Mock, fake-gcs-server and Azurite, or against external
  endpoints you configure explicitly (there are no default endpoints, and
  without the variables the tests are skipped); see its
  [README](../../Lari/Lari.AI.Storage.Integration.Tests/README.md) for the
  `LARI_TEST_*` variables.
- **Not checked by this repository:** the real AWS, Google Cloud and Azure
  services, and presigned or SAS URLs being fetched by a third-party platform.
  `TryGetPublicUrlAsync` is verified as URL generation, not as a successful
  remote download.

## Contract test parity

All four providers (plus the `InMemoryObjectStorage` test double) run the
same shared `ObjectStorageContractTests` suite (put/get round-trip, missing
key, overwrite, delete, exists, list-by-prefix, stream put/open, traversal
rejection) — see `Lari.AI.Storage.Tests/ContractTests/`. The cloud providers'
own test projects (`Lari.AI.Storage.Aws.S3.Tests`, etc.) probe their local
emulator (3 attempts, 15 seconds each) and skip the suite when unreachable — no
forced network dependency in the default test run. `Lari.AI.Storage.Integration.Tests`
additionally runs the same suite against real (or Testcontainers-provisioned)
S3Mock/fake-gcs-server/Azurite, mirroring the Mongo/Redis/Qdrant/Neo4j/PostgreSQL
integration pattern.

## See also

- [Contracts & Resolution](contracts-and-resolution.md) — the `IObjectStorage` contract and key-safety rules every provider here follows
