← [Storage](index.md) · [Documentation home](../README.md)

# User media store

The image upload route and the `mediaIds` run
field are described in [Chat image attachments](../runtime/chat-image-attachments.md), and the viewer in the
[frontend guide](../frontend/index.md#media-in-messages-mediaviewer).

A per-user store for files that belong to one user and expire: an image the user attached, a video a host module produced for
them. It sits next to `IObjectStorage` and does not replace it. The bytes live in the tenant's configured storage provider, the
index (owner, dates, state) lives in the application database, and only the owner can read the content.

## Where the code lives

| Piece | Project | Why |
| --- | --- | --- |
| `UserMediaRecord`, `UserMediaState`, `IUserMediaRecordStore` (the index port) | `Lari.AI.Core` (`Lari.AI.Core.UserMedia`) | Persistence adapters reference only Core (`PersistenceProjects_DoNotReferenceStorage`), so the index port and its record must be in Core, like `IStoragePreferenceStore`. |
| `IUserMediaStore`, `ObjectStorageUserMediaStore`, `UserMediaOptions`, `UserMediaExpiryService`, the in-memory index | `Lari.AI.Storage` | The port is next to `IObjectStorage`, it needs `IStorageUsageResolver`, and Storage already references only Core. |
| `MongoUserMediaRecordStore` | `Lari.AI.Persistence.MongoDB` | Durable index, same family as `MongoStoragePreferenceStore`. |
| `PostgresUserMediaRecordStore` | `Lari.AI.Persistence.PostgreSql` | Durable index for a PostgreSQL host. |
| `UserMediaController`, `UserMediaSharedController` | `Lari.AI.Extensions.Web` | HTTP delivery. |

## `IUserMediaStore`

```csharp
public interface IUserMediaStore
{
    Task<UserMediaRecord> PutAsync(string tenantId, string ownerUserId, UserMediaPutRequest request, Stream content, CancellationToken ct = default);
    Task<UserMediaRecord?> GetRecordAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken ct = default);
    Task<UserMediaReadResult> OpenReadAsync(string tenantId, string ownerUserId, string mediaId, UserMediaByteRange? range, CancellationToken ct = default);
    Task<UserMediaAccessGrant?> CreateAccessAsync(string tenantId, string ownerUserId, string mediaId, UserMediaDisposition disposition, TimeSpan ttl, CancellationToken ct = default);
    Task<bool> DeleteAsync(string tenantId, string ownerUserId, string mediaId, CancellationToken ct = default);
    Task<int> DeleteAllForUserAsync(string tenantId, string ownerUserId, CancellationToken ct = default);
    Task<IReadOnlyList<UserMediaRecord>> ListAsync(string tenantId, string ownerUserId, CancellationToken ct = default);
    Task<IReadOnlyList<UserMediaRecord>> ListByCorrelationAsync(string tenantId, string ownerUserId, string correlationId, CancellationToken ct = default);
    Task<UserMediaExpiryResult> ExpireDueAsync(DateTimeOffset now, int batch, CancellationToken ct = default);
}

public sealed record UserMediaRecord(
    string MediaId, string TenantId, string OwnerUserId, string StorageKey, string ContentType, long SizeBytes,
    string Sha256, string Source, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, UserMediaState State,
    string? SessionId = null, string? CorrelationId = null);

public enum UserMediaState { Available, Expired, Deleted }
```

`UserMediaPutRequest` carries the content type, the declared size, the source label (for example `chat-upload`), optional session and
correlation ids, and an optional retention that the host can use for a per-tenant or per-job policy (clamped to 1 to 30 days). The
user's file name is not part of it: the caller keeps it in the message part, and a download is named from the kind and the creation
time (for example `lari-video-20261217-184933.mp4`). The declared
size is checked against the bytes actually read.

### Rules

- **Provider.** `IStorageUsageResolver.ResolveAsync("user-media", tenantId)`. `user-media` is a configurable usage (tenant
  preference, `Modules:storage:Bindings:user-media`, `Modules:storage:DefaultProvider`, `storage-local`), so it works with every
  provider. The provider is resolved again when the sweeper deletes the object; changing the usage binding while media exists
  leaves the old objects in the old provider until they are removed by hand.
- **Key.** `user-media/{hash(tenant)}/{hash(owner)}/{mediaId}`. The hash is 32 lower-case hex characters of the SHA-256 of the id
  (so an id that is not safe for a path never reaches the provider), `mediaId` is 32 hex characters from a 128-bit random value.
  The user file name is never part of the key.
- **Owner-only read.** Every method that reads a record takes the caller's tenant and owner. A record of another user, of another
  tenant, or an unknown id gives the same answer (`NotFound`, HTTP 404). No role reads another user's content. An administrator with
  `lari.media.manage_all` lists a user's media metadata and deletes items (`api/admin/media?userId=`, audited, no access to
  the content; see the [API](../api/index.md#get-apiadminmedia-and-delete-apiadminmediamediaid)).
- **Expiry on read.** `expiresAt = createdAt + retention` (`Lari:UserMedia:RetentionDays`, default 7, 1 to 30). `OpenReadAsync`
  and `CreateAccessAsync` compare `expiresAt` with the injected clock, so a read after the deadline fails (`Expired`, HTTP 410)
  before the sweeper has run. `GetRecordAsync` and `ListAsync` report such a record with state `Expired`.
- **Quota.** `Lari:UserMedia:MaxBytesPerUser` (500 MB) and `MaxItemsPerUser` (50) count the user's available, unexpired media. A
  put over either limit throws `UserMediaQuotaExceededException` before any byte is stored; the web layer maps it to 413 with
  `code: "user_media_quota_exceeded"`. A put first checks the quota in the process (counting the puts of the owner in flight), so an
  obvious overrun is refused before its bytes are written; the record is then stored by `IUserMediaRecordStore.InsertWithinQuotaAsync`,
  which counts and inserts as one step serialized per tenant and owner across replicas (PostgreSQL: a transaction under an advisory
  lock; MongoDB: a short per-owner lease, 30 seconds, waited for up to 15 seconds; in memory: a lock). A put that lost the race to
  another replica removes its object and throws the same exception. A custom `IUserMediaRecordStore` must implement the method.
- **Early delete.** `DeleteAsync` removes the object, then marks the record `Deleted` (a tombstone, with `expiresAt` set to the
  deletion time so the tombstone follows the same 30-day rule). It is idempotent.
- **Range.** `OpenReadAsync` takes an HTTP-style byte range (`from-to`, `from-`, `-suffix`), slices the stream itself (providers
  return forward-only streams), and returns the record, the stream, the served range and the total length. An unsatisfiable range
  gives `RangeNotSatisfiable` (416).
- **Access grant.** `CreateAccessAsync` runs the owner and expiry checks, then returns the provider's signed URL when
  `TryGetPublicUrlAsync` produces one, otherwise a host token for `GET api/lari/media/{mediaId}/shared?token=...`. The token is a
  time-limited, tamper-proof value (ASP.NET data protection in the web host) bound to tenant, owner, media id, disposition and
  deadline. It is **not strictly single-use** (the design said single-use; this is a deliberate deviation): a `<video>` element sends several `Range` requests to one URL, and a one-shot
  token would break seeking. The window is short (default 300 s), the content route still checks the record on every request, so
  a deleted or expired item stops answering at once, and the token is stateless, so it works on every replica.
  A provider signed URL cannot carry the content security headers or the requested disposition; hosts that need them for every
  delivery set the `Lari:UserMedia:AccessMode` option to `host` (default `auto`).
- **Sweeper.** `UserMediaExpiryService` (hosted, `Lari:UserMedia:ExpiryIntervalMinutes`, default 60) takes a lease from the index
  store (name `user-media-expiry`, so replicas do not collide), then calls `ExpireDueAsync(now, batch)`, which walks every due record
  once in pages of `batch`. For each due record it resolves the tenant's provider, deletes the object, marks the record `Expired`; a record whose
  provider cannot be resolved or deleted is counted as failed, logged and left for the next pass without blocking the others (the
  pages advance with a keyset cursor over expiry and id). Records in state `Expired` or `Deleted` whose `expiresAt` is older than 30 days are removed from the index.
  The clock is `TimeProvider`.

### Index port

`IUserMediaRecordStore` (Core) is the persistence boundary: insert, get by `(tenant, owner, mediaId)`, replace, remove, list by
owner, list by owner and correlation id (an indexed query; a custom adapter gets a default that filters the owner list), count and total bytes of the available records of an owner, list the available records due at an instant (all tenants,
bounded batch, ordered by `expiresAt`), list the tombstones older than an instant, and `TryAcquireLeaseAsync` /
`ReleaseLeaseAsync` for the sweeper. Adapters: in-memory (default, registered by `AddLariStorage()`), MongoDB
(`AddLariMongoUserMediaRecordStore()`, collections `user_media` and `user_media_leases`) and PostgreSQL
(`AddLariPostgresUserMediaRecordStore()`, tables `lari_user_media` and `lari_user_media_leases`). A host with the in-memory index loses it at
restart (the bytes are then orphaned and never expire) and does not share it between replicas. So the reference host registers the store unless
`Lari:Deployment:MultiReplica` is on and the persistence provider is neither MongoDB nor PostgreSQL (`Lari:UserMedia:Enabled`, below).

## Configuration

| Key | Default | Rule |
| --- | --- | --- |
| `Lari:UserMedia:Enabled` | `auto` | Read by the reference host only. `auto` registers the store, except for a replicated host with neither MongoDB nor PostgreSQL; `true` forces it on, `false` leaves it off (every route then answers 404 `user_media_not_configured`) |
| `Lari:UserMedia:RetentionDays` | 7 | 1 to 30 |
| `Lari:UserMedia:TenantRetentionDays:{tenantId}` | `RetentionDays` | 1 to 30; the retention of one tenant, applied to media stored from then on |
| `Lari:UserMedia:MaxBytesPerUser` | 524288000 (500 MB) | at least 1 |
| `Lari:UserMedia:MaxItemsPerUser` | 50 | at least 1 |
| `Lari:UserMedia:MaxImageBytes` | 10485760 (10 MB) | at least 1; the largest image `POST api/lari/media/uploads` accepts |
| `Lari:UserMedia:AccessTtlSeconds` | 300 | 10 to 3600 |
| `Lari:UserMedia:AccessMode` | `auto` | `auto` (provider URL when available) or `host` |
| `Lari:UserMedia:ExpiryIntervalMinutes` | 60 | 1 to 1440 |
| `Lari:UserMedia:ExpiryBatchSize` | 100 | 1 to 1000 |

An invalid value stops the host at start with a message that names the key.
A host whose policy needs another retention for one item passes it in `UserMediaPutRequest`.

## HTTP

Authenticated callers with a tenant claim (as `SessionsController`); the owner is the `NameIdentifier` claim. When the host did
not register the store, every route answers 404 `user_media_not_configured`.

| Method and route | Answer |
| --- | --- |
| `GET api/lari/media` | The caller's media metadata (never content), newest first. |
| `GET api/lari/media/{mediaId}/content?disposition=inline\|attachment` | The bytes, `Range` supported (200, 206, 416); 404 for a record that is not the caller's; 410 `user_media_expired` / `user_media_deleted`. |
| `POST api/lari/media/{mediaId}/access` | Body `{ disposition? , ttlSeconds? }` gives `{ mode: "signed-url" \| "host-token", url, expiresAt }`. |
| `DELETE api/lari/media/{mediaId}` | 204, owner only; 404 otherwise. |
| `GET api/lari/media/{mediaId}/shared?token=...` | Anonymous; the token replaces the bearer header. Same delivery as `content`. |

Delivery headers: `X-Content-Type-Options: nosniff`, `Cache-Control: private, no-store`,
`Content-Security-Policy: sandbox; default-src 'none'`, `Referrer-Policy: no-referrer`, `Accept-Ranges: bytes`, `Content-Disposition` inline or attachment (the
file name is ASCII-safe and comes from the record, never from the key).

## Registration

```csharp
services.AddLariStorage();
services.AddLariStorageLocal(configuration);       // or another provider
services.AddLariUserMedia(configuration);          // store, options, sweeper
services.AddLariWeb();                             // supplies the data-protection token protector (a host without it can only issue provider URLs)
services.AddLariMongoUserMediaRecordStore();       // durable index (optional; in-memory otherwise)
```

## Related documentation

- [Contracts and resolution](contracts-and-resolution.md#storage-usages-what-writes-where)
- [Providers](providers.md)
