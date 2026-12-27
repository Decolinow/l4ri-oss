← [Storage](index.md) · [Documentation home](../README.md)

# Contracts & Resolution

## `IObjectStorage`

Every provider adapter implements this. `Lari.AI.Storage.Ports`.

```csharp
public interface IObjectStorage
{
    string ProviderName { get; }
    Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default);
    Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default);
    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default);

    // Optional stream-transfer methods. The default upload buffers the full
    // object in memory; providers may override it for direct or disk-spooled
    // transfers (as the in-tree adapters do).
    async Task<string> PutAsync(Stream content, string key, string contentType, long sizeBytes, string? fileName = null, CancellationToken cancellationToken = default);
    async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default);

    // Default interface method — type, size and file name without the content.
    // The local and S3 providers answer from metadata; Azure Blob and GCS keep the
    // default (correct, but it loads the whole object) until they override it.
    async Task<StoredObjectInfo?> GetInfoAsync(string key, CancellationToken cancellationToken = default);

    // Default interface method — any key of the whole store other than excludeKey, or null.
    // The layout guard uses it to learn whether a store already holds data. The default takes
    // the first key of ListAsync (expensive for a large listing); the four in-tree providers read one page of two keys.
    async Task<string?> FindAnyObjectKeyAsync(string? excludeKey = null, CancellationToken cancellationToken = default);

    // Default interface method — optional public-URL capability.
    // Returns null when the provider/configuration can't produce one; callers
    // must treat null as "unsupported here," not as an error.
    Task<string?> TryGetPublicUrlAsync(string key, TimeSpan expiresIn, CancellationToken cancellationToken = default);
}
```

### `TryGetPublicUrlAsync` support by provider

| Provider | Supported? | Notes |
| --- | --- | --- |
| `aws-s3` | Yes | `IAmazonS3.GetPreSignedURLAsync` — local SigV4 signing, no network call |
| `azure-blob` | Yes, when the client holds a shared-key credential | `BlobClient.GenerateSasUri`; every connection-string configuration this codebase supports qualifies |
| `gcp-gcs` | Only when `JsonCredentialsPath` is configured | `UrlSigner` needs an actual private key to sign; Application Default Credentials generally cannot sign without IAM Credentials API impersonation, so ADC-only setups get `null` |
| `storage-local` | No | No public serving endpoint by design — always `null` |

A `null` result means "this tenant's storage provider/configuration can't
produce a public URL right now," not a transient failure worth retrying.

The in-tree cloud providers paginate `ListAsync` over the backing store and
propagate page-request failures rather than returning a partial success (the
interface XML comment currently says otherwise). The contract does not
promise a point-in-time snapshot, ordering, or useful latency
for high-cardinality prefixes (thousands+ of keys under one prefix); use a
database index or queue for those workloads rather than repeatedly scanning
object keys.

### `StoredObject`

```csharp
public sealed record StoredObject(
    string Key,
    byte[] Content,
    string ContentType,
    long SizeBytes,
    string? FileName = null);
```

Use `byte[]` (`PutAsync(StoredObject, ...)`/`GetAsync`) for small/medium
objects; use the stream overloads when buffering the whole object would matter.
All in-tree providers override stream upload, but a third-party provider that
relies on the interface default buffers the full input in memory. When only the
content type and size are needed (for example by a publishing adapter that
streams the media afterwards), call `GetInfoAsync`, which returns a
`StoredObjectInfo(Key, ContentType, SizeBytes, FileName)` without reading the
content where the provider overrides it; the default implementation loads the
object body.

### `StorageKeyValidator`

`Lari.AI.Storage.Domain`. The shared key-safety boundary every provider
calls before touching a key:

- Keys must be non-empty and relative on every supported OS. Leading `/` or `\`,
  platform-rooted paths, and Windows drive prefixes such as `C:/file.bin` or
  drive-relative `C:file.bin` are rejected independently of the host OS.
- Normalized to forward-slash form.
- `.`/`..` are rejected only as a literal path **segment** — embedded
  double-dots like `na..me.bin` are benign and accepted (no blanket
  `Contains("..")` check).

`storage-local` layers portable filesystem rules on top (Windows-reserved
device names, characters invalid in Windows filenames, control characters,
trailing dot/space segments, and its own sidecar/temp suffix) because it maps
keys to disk paths. These rules apply on Linux too, so an object stored locally
has the same key when the data directory moves to Windows. Cloud providers keep
only the shared relative-key boundary because object keys are opaque to
S3/GCS/Azure Blob.

## `IStorageProviderRegistry`

Process-wide catalog mapping provider name → `IObjectStorage` instance for
every provider wired into the host — populated at startup from each
provider's own `Add*` extension method, not tenant-scoped.

```csharp
public interface IStorageProviderRegistry
{
    IObjectStorage? TryGet(string providerName);
    IReadOnlyCollection<IObjectStorage> All { get; }
}
```

## `IStorageUsageResolver` and resolution precedence

```csharp
public interface IStorageUsageResolver
{
    Task<IObjectStorage> ResolveAsync(
        string usage,
        string tenantId,
        CancellationToken cancellationToken = default);
}
```

`StorageUsageResolver` (the default implementation) resolves a usage in this
order — **there is never a silent fallback**, at any step:

1. **Tenant override** — `IStoragePreferenceStore.GetAsync(tenantId, usage)` (a Core port in `Lari.AI.Core.Modules.Ports`).
   Lets a tenant pick a different provider for a usage than the host default
   without a host config change. A hosting application decides how this
   preference is configured and persisted.
2. **Host config binding** — `Modules:storage:Bindings:{usage}`. Both the
   documented PascalCase form (`Bindings:SocialMedia`) and the runtime
   kebab-case usage id (`Bindings:social-media`) are honored; values are
   trimmed.
3. **Host default** — `Modules:storage:DefaultProvider`, falling back to
   `storage-local` (`StorageUsageResolver.DefaultProviderName`) if unset or
   whitespace-only.
4. **Registry lookup** — the resolved name must exist in
   `IStorageProviderRegistry`; an unknown name throws
   `StorageProviderNotConfiguredException`.
5. **Enablement gate** — the provider's module must be enabled for the tenant
   in `IModuleEnablementStore`; disabled/missing throws
   `ModuleNotEnabledException`. This gate always
   runs last, regardless of which step above supplied the provider name — a
   tenant preference naming a disabled provider is rejected exactly like a
   host binding would be, never silently skipped.

### The two layers of the returned storage

What `IStorageProviderRegistry.TryGet` and `IStorageUsageResolver.ResolveAsync` return is not the raw provider but a
`PrefixedObjectStorage` view of it. The registry wraps each provider with the provider's `BasePath` (always, so the layout
marker is hidden from listings even with an empty base path); after the five steps above the resolver verifies the layout once
per provider and process (`StorageLayoutVerifier`: the layout marker, the refusal when the store holds objects the layout would
hide) and, when the tenant prefix is on, wraps the result with the tenant folder (cached per provider and tenant). Consumers keep
logical keys: the prefix is removed from every key that comes back, and `TryGetPublicUrlAsync` signs the full key. A layout
refusal at resolve time is a `StorageLayoutException` with the same text as the start-up refusal. The settings, the marker and
the ways out of a refusal are in [Providers](providers.md#storage-layout-base-path-tenant-folder-and-the-layout-marker). A
host-supplied `IStorageUsageResolver` bypasses the tenant folder unless it applies it itself.

### Renamed usages and legacy aliases

A renamed usage keeps its deprecated name readable. `StorageUsages.GetLegacyAliases(usage)`
lists the aliases of a usage; today `social-media` has one, `channel-media`. Steps 1
and 2 probe the usage first and then its aliases, layer by layer: the tenant
preference for `social-media`, the tenant preference for `channel-media`, the host
binding for `social-media`, the host binding for `channel-media`, then steps 3 to 5
unchanged. A tenant override therefore still beats a host binding whichever name it
was stored under, and the new name wins inside the same layer. The alias is one way:
resolving `channel-media` (WhatsApp) never reads `social-media`. It changes which
key is read, never which provider is accepted, so the registry lookup and the
enablement gate still apply to the result. A host-supplied `IStorageUsageResolver`
gets no alias for free and should read `GetLegacyAliases`. `channel-media` as a Social
usage is deprecated from 0.1.0-beta-01.

## Storage usages: what writes where

Every feature that keeps files or objects names a **usage**. The registry is `StorageUsages.Known` (`Lari.AI.Storage.Domain`),
and `GET /api/admin/storage/preferences/usages` returns it. A configurable usage resolves through the precedence above:
the tenant preference, else the host binding `Modules:storage:Bindings:{usage}`, else `Modules:storage:DefaultProvider`,
else `storage-local`. With nothing configured every one of them lands on `storage-local`, which is what the adapters did
before the usages were listed, so no key and no stored file moves.

| Usage | Configurable | Written and read by | Default | Configuration keys and, for a local-only area, why |
| --- | --- | --- | --- | --- |
| `social-media` | Yes | Facebook Page, Instagram, TikTok and YouTube publishing adapters read the media to publish | Host default provider | Tenant preference, `Modules:storage:Bindings:social-media`, `Modules:storage:DefaultProvider` |
| `channel-media` | Yes | WhatsApp media downloader (inbound attachments); also read as the legacy alias of `social-media` | Host default provider | Same keys with `channel-media`; deprecated as a Social usage |
| `channel-store` | Yes | WhatsApp blob-backed inbox, outbox and processed-event stores (`WhatsApp:StoreMode = Blob`) | Host default provider | Same keys with `channel-store` |
| `generated-media` | Yes | Host code that keeps what a generation provider returned (speech, image, video, talking avatar); the AvatarStudio sample stores its outputs through it | Host default provider | Same keys with `generated-media` |
| `rag-sources` | Yes | `ObjectStorageRagSourceFileStore`: the original files of [knowledge base documents](../rag/index.md#downloading-source-documents), one object per uploaded or imported file, served only through the API | Host default provider | Same keys with the usage `rag-sources` |
| `usage-export` | Yes | `UsageExportService` (`Lari.AI.Analytics.Parquet`): the Parquet files and day manifests of the [usage export](../operations/usage-export.md), with temporary files under `Billing:Export:TempPath` | Host default provider | Same keys with `usage-export` |
| `user-media` | Yes | `ObjectStorageUserMediaStore` ([User media store](user-media.md)): per-user files that only their owner reads and that expire (7 days by default); the hourly `UserMediaExpiryService` deletes the objects | Host default provider | Same keys with `user-media`; the key is `user-media/{hash(tenant)}/{hash(owner)}/{mediaId}`, the index is `IUserMediaRecordStore` |
| `agent-files` | No | `LocalAgentFileStore`: uploaded files, run attachments, files a CLI agent produced; also the saved long chat messages (`LocalLargeInputStore`, one file per message plus metadata, [Long input as a file](../runtime/long-chat-input.md)) | `Agent:WorkspaceDirectory`, one private folder per tenant and user, removed after `Runtime:Tools:UploadRetentionHours` | Local because tools and CLI processes open these files by path and the files are short-lived copies. Keys: `Agent:WorkspaceDirectory`, `Runtime:Tools:UploadRetentionHours` (24) |
| `tool-output` | No | `DefaultToolOutputMaterializer`: tool results longer than the inline limit | The agent workspace under `.lari-temp/tool-output`, removed after `Runtime:Tools:OutputRetentionHours` | Local because `read_file` resolves workspace paths. Keys: `Agent:WorkspaceDirectory`, `Runtime:Tools:OutputRetentionHours` (24) |
| `cli-workspace` | No | CLI agent run directories (working, home and temporary) | `Runtime:CliAgents:WorkspaceRoot`, else `lari-cli-agents` in the system temporary directory | Local because a child process works in the directory directly; with replicas it stays per pod (an `emptyDir`), never the network volume. Key: `Runtime:CliAgents:WorkspaceRoot` |
| `cli-sessions` | No | `CliSessionVault`: the sealed, resumable CLI sessions | `Runtime:CliAgents:SessionsRoot`, else `sessions` under the CLI workspace root | Local because the CLI needs the unpacked directory on disk while it runs; only the sealed copy rests. With replicas the sessions root is on the shared workspace volume so a session resumes on any pod ([Replicated install](../operations/replicated-install.md)). Keys: `Runtime:CliAgents:SessionsRoot`, `Runtime:CliAgents:WorkspaceRoot`, `Runtime:CliAgents:SessionEncryptionKey` |

The four areas that are not configurable stay on the host disk on purpose: tools and CLI child processes open those
files by path (`read_file`, the CLI working directory), the files are short-lived working copies rather than the system
of record, and a remote provider would add a download step to every read. They are listed so the whole picture is
visible; `PUT /api/admin/storage/preferences/{usage}` refuses them with `400`.

Not storage usages, and why: generation providers (image, speech, video, voice, avatar) return bytes and write nothing
themselves; RAG uploads and imports are parsed in memory and only the extracted text and chunks are stored, in the
document and vector stores; the document parsing and OCR modules work in memory; run artifacts are records in the run
store (the files they point to are `agent-files`); the model catalog and similar caches are in memory; the
`aws-s3` and `gcp-gcs` providers spool an upload to a temporary file inside the provider, and the `storage-local`
provider is itself the disk backend.

### Exceptions

| Exception | When |
| --- | --- |
| `StorageProviderNotConfiguredException` | Resolved name isn't in the registry, or isn't a `ModuleCategory.Storage` descriptor |
| `ModuleNotEnabledException` | Resolved provider's module isn't enabled for the tenant |
| `StorageLayoutException` | The configured `BasePath` or `TenantPrefix` disagrees with the layout marker, or the store holds objects the layout would hide (raised at start for the default and bound providers, at resolve for any other) |

## See also

- [Providers](providers.md) — what each concrete `IObjectStorage` implementation does with `PutAsync`/`GetAsync`/streaming
