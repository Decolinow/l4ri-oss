← [Storage](index.md) · [Documentation home](../README.md)

# Admin and tenant preferences

![Storage preferences listing every usage with its provider](../screenshots/ui/48-storage-preferences.png)

*The storage preferences screen. See the [screenshot gallery](../frontend/screenshots.md#48-storage-preferences).*

Storage preferences let an administrator choose a wired Storage provider for a
usage (for example, `social-media`) for the current tenant. A preference stored under the deprecated name `channel-media` is still listed and removable under that name, and the Social adapters still honor it when no `social-media` preference exists. They are the first
step in the [resolution precedence](contracts-and-resolution.md#istorageusageresolver-and-resolution-precedence).

## Preference store

`IStoragePreferenceStore` (a Core port in `Lari.AI.Core.Modules.Ports`, with
`StoragePreferenceRecord` in `Lari.AI.Core.Modules.Domain`) stores records keyed by
`(tenantId, usage)`. A missing record means “no tenant override”; the resolver
continues to the host binding/default and then applies the module enablement
gate.

`AddLariStorage()` registers `InMemoryStoragePreferenceStore` as the default
implementation. Preferences are therefore process-local and are lost on
restart unless the host registers a durable store. The default is registered
with `TryAddSingleton`, so a host may register its own implementation first.

Two durable adapters ship in the persistence packages, which depend only on
`Lari.AI.Core` (Storage is for files, so no persistence package references
`Lari.AI.Storage`):

| Backend | Package | Registration | Storage |
| --- | --- | --- | --- |
| MongoDB | `Lari.AI.Persistence.MongoDB` | `AddLariMongoStoragePreferenceStore()` (after `AddLariMongoPersistence`; also registers an `IMongoCollectionMigration`) | Collection `storage_preferences`, unique index `(TenantKey, UsageKey)` |
| PostgreSQL | `Lari.AI.Persistence.PostgreSql` | `AddLariPostgresStoragePreferenceStore()` (after `AddLariPostgresPersistence`) | Table `lari_storage_preferences`, created on first use |

Both registrations are opt-in and use `AddSingleton`, so the durable store wins
over the `AddLariStorage()` default whichever is called first. A host store
registered before `AddLariStorage()` (and no durable call) also wins, because
the default is skipped; a store registered later with `AddSingleton` replaces
an earlier one. The tenant id and the usage are matched case-insensitively and
trimmed (both keys are stored lower-cased; the record keeps the original
casing), and `ListAsync` returns one tenant's records ordered by usage. The
store is read on every resolve (one indexed point read) and is not cached, so
a change made on another replica applies immediately.

## Admin API

`StoragePreferencesAdminController` requires the `lari.system.configure` permission. The
tenant is taken from the authenticated `tenant_id` claim, falling back to
`default` when the claim is absent.

| Method | Route | Behavior |
| --- | --- | --- |
| `GET` | `/api/admin/storage/preferences` | List preferences for the current tenant |
| `GET` | `/api/admin/storage/preferences/{usage}` | Get one preference; returns 404 when unset |
| `PUT` | `/api/admin/storage/preferences/{usage}` | Set or replace a preference using `{ "providerName": "..." }` |
| `DELETE` | `/api/admin/storage/preferences/{usage}` | Remove a preference; returns 404 when unset |
| `GET` | `/api/admin/storage/preferences/usages` | List the usages the host registers, the provider each resolves to by default, and whether the tenant has a preference; each configurable row also carries a `layout` object (null for local areas) |
| `GET` | `/api/admin/storage/preferences/layout` | The layout of each object provider: `basePath`, `tenantPrefixSetting`, the effective `tenantPrefix` and a store check `state` (`verified`, `marker`, `fresh`, `mismatch`, `unavailable`). Read-only: it never writes the marker and never returns provider error text |

`GET .../usages` is what the console uses to list every usage. It returns one row per usage in the framework registry
(`displayName`, `description`, `writtenBy`, `defaultBehavior`, `configurable` and, for a local area, `reason`; see
[the usage table](contracts-and-resolution.md#storage-usages-what-writes-where)), per usage with a host binding (`Modules:storage:Bindings:{usage}`) and per usage the tenant has a preference for,
ordered by usage. The list is advice and does not limit `PUT` for a host-defined usage name, but a local area (`agent-files`,
`tool-output`, `cli-workspace`, `cli-sessions`) is refused with `400`.
See the [API reference](../api/index.md#admin--storage-preferences-apiadminstoragepreferences).

`PUT` accepts only a provider that is both wired into the host and registered
as a Storage-category module. A provider may be disabled when the preference
is saved; the resolver's enablement gate prevents it from being used until it
is enabled. Removing the override returns resolution to the host binding or
default.

## Frontend

The shared web package contains `StoragePreferencesPanel` under
`frontend/packages/web/src/features/admin-storage/`. It uses the authenticated
API client and the Storage-category modules supplied by the admin page. The
panel lists preferences, lets an administrator select an available provider
for a usage, and removes an override after confirmation. A table lists every usage with its description, who writes
it and a provider select (the first option is the host default and shows which provider it is); the local areas show
"Local, not configurable" with the reason. Below it the stored preferences are listed, and the add form takes a
host-defined usage name as a combo (the registered configurable usages are suggested; with a host that has no usage
list the field is free text). Hosts that use this
shared package can include the panel in their admin navigation.

The panel shows a short hint that the provider settings (bucket, credentials, root path) are
configured by the operator in the host and cannot be edited here; the tenant only chooses which
enabled provider serves each usage. The same read-only rule applies in the module `Configure`
dialog, where all storage parameters are shown as host-managed without a Save button. See
[Providers](providers.md#storage-adapters-and-configuration-scope).

## See also

- [Contracts and Resolution](contracts-and-resolution.md) — provider selection and enablement behavior
- [Providers](providers.md) — provider names and configuration
- [Administration](../administration/index.md) — other shared admin features
