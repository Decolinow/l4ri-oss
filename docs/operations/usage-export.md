← [Documentation home](../README.md)

# Parquet export of the usage data

`Lari.AI.Analytics.Parquet` exports the usage ledger, the generation rows and the daily rollups of [Billing and pricing](../core/billing-and-pricing.md#usage-analytics) as Parquet files to a storage provider the operator configured (S3-compatible, Azure Blob, Google Cloud Storage or local disk). The files are meant for a warehouse or a notebook and for keeping the history after the raw rows are trimmed. Parquet is the only format; the export has no migration, backfill or legacy path (a day is exported from the stores as they are today).

## Status of this feature

The export project, its schema, the per-day state stores (MongoDB and PostgreSQL), the service, the scheduled trigger and the administration endpoints are built and tested with in-memory stores and the local provider, and the reference API host, the Helm chart, the Compose file and the Usage analytics screen carry it. Off by default: switch it on with `Billing:Export:Enabled` and the module `usage-export-parquet` (see below). The contract tests of the two durable state stores (real MongoDB 8.0 and PostgreSQL 17) and the provider cases against s3mock, Azurite and fake-gcs-server (`UsageExportProviderTests`) run against real services (see [What was verified](#what-was-verified)). The DuckDB read of the exported files is a manual check.

## What it takes to export a tenant

All of these must hold, or the tenant is skipped:

1. The host switch `Billing:Export:Enabled` is `true`, and `Billing:Export:UserKeySecret` holds at least 32 characters (the host fails at startup without it).
2. The tenant enabled the module `usage-export-parquet` (category `Export`, "Usage export (Parquet)") in the Modules screen. Modules default to off.
3. A durable export state store exists (`IUsageExportStateStore`, registered by the MongoDB and PostgreSQL persistence packages) and the storage layer resolves a provider for the usage `usage-export`: the tenant preference, else `Modules:storage:Bindings:usage-export`, else `Modules:storage:DefaultProvider`, else `storage-local`. The export writes logical keys only; the [base path and tenant folder](../storage/providers.md#storage-layout-base-path-tenant-folder-and-the-layout-marker) are added by the storage layer, so two tenants never share a key.

Call `AddLariUsageExport(configuration)` after the persistence and storage registrations. Without a state store it registers the descriptor and the options only; the endpoints then answer `404 export_not_configured`.

## What is exported, and when

Three datasets, each switchable with `Billing:Export:Datasets`: `ledger` (one row per ledger row), `generation` (one row per generation usage row) and `rollup` (the daily rollup rows). Session aggregates are not exported: they are derived and mutable, and the rollup kind `SessionsStarted` carries the counts.

The export works **per closed UTC day and dataset**, not with a timestamp cursor, because a cursor cannot see a late row (the ledger outbox replays a row stamped at the call time after the cursor passed it). A day is closed once `UtcNow >= day end + Billing:Analytics:Rollups:GraceMinutes` (default 60 minutes). A closed day is exported in full when any of these is true:

- it has no state yet (first export);
- the number of rows in the store differs from the rows written last time (a late row);
- for `rollup`: the day was rolled again (`RolledAt` differs); a day that is not rolled, is dirty or has another schema version waits for the rollup job;
- the day state was deleted: the administrator's [repricing](../core/billing-and-pricing.md#usage-analytics) deletes the export state of every day whose costs it changed, so the next run writes those days again;
- the schema version differs, or the run is forced.

Writing a day again writes new parts whose names carry the next manifest version (`part-v2-000001.parquet`), so it never overwrites a file the manifest in force lists; it then writes the manifest with that version and deletes the parts that are no longer listed (the earlier version's parts, and any file a failed run left) only after the manifest is stored. A reader that holds the old manifest keeps finding every part it lists until the new manifest replaces it, and a failure before the manifest leaves the day as it was. The names are still deterministic for one version: a retry of a failed run reuses the same version and the same names. The state of a day is saved last and holds the rows actually written, so a row that arrives while the day is being read makes the next run export the day again. A failure in the middle of a day leaves no state for that day; the run ends for the tenant and the next run resumes, and the final file set equals an uninterrupted run. A day with no rows of a dataset writes no file for it. **Late rows on a purged day.** Once the raw-row retention has deleted the rows of a day (the day is before the tenant's `RawPurgedBefore`), a ledger or generation row that shows up on it later is not exported: the raw read of that day would hold only that row, and writing the day again would replace the full file with it. The day keeps its exported files and manifest, the run logs a warning with the number of rows found and the number exported, and a forced run does the same.

## Layout

The keys are logical keys; `<prefix>` is `Billing:Export:Prefix` (default `usage`).

```
<prefix>/v1/dataset=ledger/date=2026-11-25/part-v1-000001.parquet
<prefix>/v1/dataset=generation/date=2026-11-25/part-v1-000001.parquet
<prefix>/v1/dataset=rollup/date=2026-11-25/part-v1-000001.parquet
<prefix>/v1/_manifest/date=2026-11-25.json
```

The folders follow the Hive convention (`dataset=` and `date=`), so DuckDB, Spark, Athena and BigQuery read them as partitions. A day of a dataset is split in `(timestamp, id)` order into parts of at most `Billing:Export:MaxRowsPerFile` rows (default 250,000, about 10 MB compressed); row groups hold 50,000 rows; compression is `snappy` (default) or `zstd`.

The schema version is in the path (`v1`). Inside a version only new nullable columns are added; a renamed, removed or re-typed column starts `v2` in a new path and the `v1` path stays in place. The exporter writes the current version only. Every file carries the key-value metadata `lari.schema_version`, `lari.dataset`, `lari.tenant_id`, `lari.day`, `lari.exported_at`, `lari.row_count` (the rows of that file) and `lari.user_key_algorithm` (`hmac-sha256-hex`).

**The manifest** of a day is written last, and the parts it lists are never overwritten (a later version has other names). A consumer that needs a consistent day reads the manifest first and the parts it lists; a consumer that globs the folders can see the parts of two versions of a day for a short time (new parts before the manifest, old parts until they are deleted after it), so it should glob through the manifest, or take the highest `part-v<N>-` of the day.

```json
{
  "schema": 1, "tenantId": "t1", "date": "2026-11-25", "version": 3, "exportedAt": "2026-11-26T02:31:05Z",
  "reason": "late-rows", "userKeyAlgorithm": "hmac-sha256-hex",
  "datasets": { "ledger": { "rows": 11204, "parts": [ {
      "key": "usage/v1/dataset=ledger/date=2026-11-25/part-v1-000001.parquet", "rows": 11204, "bytes": 912345,
      "minTimestamp": "2026-11-25T00:00:00.012Z", "maxTimestamp": "2026-11-25T23:59:58.901Z" } ] } }
}
```

`version` starts at 1 and grows each time the day is written again; `reason` is `initial`, `late-rows`, `repriced`, `rolled`, `schema` or `forced`. A repriced day is written in two steps when rollups are on: the ledger and generation datasets first (reason `repriced`, the old rollup part stays listed), and the rollup dataset once the rollup job rolled the day again (reason `rolled`, the next version).

## Schema v1

`string` is `BYTE_ARRAY (STRING)`, `timestamp` is `INT64 TIMESTAMP(MICROS, isAdjustedToUTC = true)`, `decimal` is `DECIMAL(38,12)`, `date` is `INT32 DATE`. R is required, O is optional (nullable). Costs are rounded half-even to 12 fractional digits on write (a C# `decimal` has more, so a sum can differ from the database below 1e-12 per row) and timestamps are truncated to whole microseconds. The cost is the stored (frozen) cost with its currency and `repriced_at`; there is no recomputed price, and a null cost means unpriced.

| Dataset | Columns |
| --- | --- |
| `ledger` | `tenant_id` string R; `id` string R; `timestamp` timestamp R; `purpose` string R (the enum name); `user_key` string O; `session_id`, `run_id`, `root_run_id`, `agent_id` string O; `provider` string O (the provider of the priced model); `executor` string O; `model` string O; `collection` string O; `tokens` int64 R; `input_tokens`, `output_tokens`, `cache_read_tokens`, `cache_write_tokens`, `cache_write_1h_tokens`, `reasoning_tokens` int64 O; `cost` decimal O; `currency` string O; `repriced_at` timestamp O; `is_estimated`, `is_partial`, `usage_unavailable` boolean R; `service_tier` string O (the tier the provider served the call in: `priority`, `flex`, `reserved`, `default`; null when it reported none, and absent from files written before this column) |
| `generation` | `tenant_id` string R; `id` string R; `timestamp` timestamp R; `user_key` string O; `session_id`, `run_id`, `agent_id` string O; `operation` string R (full, for example `image:per_image`); `kind` string R (before the first colon); `unit` string O (after it); `provider` string R; `model_id` string O; `units`, `unit_cost` decimal R; `total_cost` decimal O (null when the call could not be priced: an unknown cost is never exported as zero); `currency` string R (`USD` when the row has none); `unpriced` boolean R (an unpriced row has `operation` equal to its kind, no `unit`, and zero units) |
| `rollup` | `tenant_id` string R; `day` date R; `kind` string R (`Ledger`, `Generation`, `SessionsStarted`); `user_key` string O; `agent_id`, `provider`, `model`, `executor`, `operation`, `currency` string O; `purpose` string O (the enum name); `calls`, `tokens`, `input_tokens`, `output_tokens`, `cache_read_tokens`, `cache_write_tokens`, `cache_write_1h_tokens`, `reasoning_tokens`, `unpriced_calls`, `unavailable_calls`, `estimated_calls`, `partial_calls`, `sessions` int64 R; `cost`, `units` decimal R; `rolled_at` timestamp R; `schema_version` int32 R |

The empty-string sentinels of the rollup (no user, agent, provider, model, executor, operation, currency) and "no purpose" are written as null.

## Personal data: the user key

User ids are never written. Every user id is replaced by `user_key = lower-hex(HMAC-SHA256(secret, tenantId + 0x1F + userId))` (64 characters) with the operator's secret `Billing:Export:UserKeySecret`. The key is stable inside a tenant, so an analysis can group by user, and it differs across tenants for the same user id. No names, e-mail addresses or raw ids are written, and there is no mode that writes them. A blank user id has no key (null).

The operator is the controller of the exported files and answers for erasure. Rotating or destroying the secret unlinks every id exported with it: files exported afterwards carry different keys, so force an export of an interval to rewrite older days with the new secret. Keep the secret in a Secret store, never in a ConfigMap or a log. Files at rest are protected by the bucket's own encryption policy, which the operator owns.

## Triggers

**Scheduled.** `UsageExportHostedService` wakes every 5 minutes and exports each active tenant whose last success is before today's `Billing:Export:Schedule` (UTC `HH:mm`, default `02:30`) once that time has passed. A tenant whose last run failed is tried again after 30 minutes. A tenant whose lease another replica holds is skipped. The tenant is exported under the lease `usage-export:{tenantId}` (30 minutes, renewed after every day) taken through the distributed lock service; without a lock service a run in the same process is still refused while another is running. The export runs after the rollup job in practice: the rollup of yesterday exists well before 02:30, and a day that is not rolled yet is exported by a later run.

**Manual.** See [the API reference](../api/index.md#admin--usage-export-apiadminanalyticsusageexport): `POST /api/admin/analytics/usage/export` runs an interval (administrator, own tenant, audited as `UsageExportRun`) and `GET /api/admin/analytics/usage/export/status` returns the status.

## Configuration

`Billing:Export:*` (environment `Billing__Export__*`). A value outside its range stops the host at startup with the key in the message.

| Key | Default | Validation |
| --- | --- | --- |
| `Enabled` | `false` | boolean |
| `Datasets` | `ledger,generation,rollup` | comma list of the three names, no duplicates, not empty |
| `Schedule` | `02:30` | `HH:mm`, 24-hour, UTC |
| `Compression` | `snappy` | `snappy` or `zstd` |
| `MaxRowsPerFile` | `250000` | 1000 to 5000000 |
| `Prefix` | `usage` | relative key prefix: segments of letters, digits, `.`, `_`, `-`; no `.` or `..` segment; at most 64 characters |
| `TempPath` | `<agent workspace root>/.lari-system/export-tmp` | absolute or relative to the agent workspace root; must not overlap the `storage-local` folder or another local folder (the API checks this at startup) |
| `UserKeySecret` | none | at least 32 characters when `Enabled` is `true`; never logged |

Each file is built in a temporary file under `TempPath` (Parquet needs a seekable stream, and the chart's `/tmp` is small), handed to the provider and removed again. The grace period is the existing `Billing:Analytics:Rollups:GraceMinutes`.

### Helm, Compose and the administration card

Helm: `api.config.billing.export.enabled`, `.datasets`, `.schedule`, `.compression`, `.prefix` render `Billing__Export__*` into the ConfigMap; the HMAC secret is never a value: `api.config.billing.export.userKeySecretRef` (`name`, `key`) is wired as `Billing__Export__UserKeySecret` by `secretKeyRef`, and the render fails when the export is enabled without it, with an unknown compression, dataset or schedule, or when `api.config.billing.analytics.retentionRawDays` is above 0 without `rollupsEnabled` and an export of the ledger and generation datasets. Compose: `LARI_USAGE_EXPORT_ENABLED`, `LARI_USAGE_EXPORT_DATASETS`, `LARI_USAGE_EXPORT_SCHEDULE`, `LARI_USAGE_EXPORT_USER_KEY_SECRET`, `LARI_USAGE_ROLLUPS_ENABLED`, `LARI_USAGE_GRACE_MINUTES` and `LARI_USAGE_RETENTION_RAW_DAYS`, all with the host defaults. Keep the user key secret: a new secret gives every user a new key in the later files and the history no longer joins.

The **Usage export** card on the Usage analytics screen (Administrator) shows the switches, the datasets, the last run, the next run and the last error, and **Run now** runs an interval, optionally with force. The Modules screen lists `usage-export-parquet` under the category **Export**.

## Packaging and third-party licences

The project is `Lari.AI.Analytics.Parquet` (tests `Lari.AI.Analytics.Parquet.Tests`). It references `Lari.AI.Core` and `Lari.AI.Storage` only, like the other adapters (an architecture test pins this), and it is packed with the module packages. The export state port and records are in Core (`IUsageExportStateStore`, `IUsageExportService`), because a retention of the raw rows must read the state before it deletes a day; the MongoDB collections are `lari_usage_export_days` and `lari_usage_export_status`, and the PostgreSQL tables have the same names.

The writer is [Parquet.Net](https://github.com/aloneguid/parquet-dotnet) 6.1.0 (MIT), pinned in `Directory.Packages.props`, used through its low-level column API only (no reflection serializer). Its dependencies are `CommunityToolkit.HighPerformance` 8.4.2 (MIT), `K4os.Compression.LZ4` 1.3.8 (MIT; the package metadata names no licence expression, only a link to the licence file in its repository, whose text is the MIT licence), `Microsoft.IO.RecyclableMemoryStream` 3.0.1 (MIT), `Snappier` 1.3.1 (BSD-3-Clause) and `ZstdSharp.Port` 0.8.8 (MIT). All are compatible with the AGPL of this repository; each stays under its own licence, as [Licensing](../licensing.md#notices-and-third-party-software) says.

## What was verified

Verified on a Windows host with the .NET 10 SDK and a working NuGet restore, with a scratch console project and the unit tests:

| Question | Result |
| --- | --- |
| Package licence and version | Parquet.Net 6.1.0, MIT, `net10.0` target; a 6.1.1 pre-release exists and is not used |
| `DECIMAL(38,12)` | Written and read back with 12 fractional digits; nullable and required columns round-trip; the file schema has the `DECIMAL` annotation and scale 12 |
| Microsecond timestamps | The writer needs `DateTimeFormat.Timestamp` with `isAdjustedToUTC` and a microsecond unit. `DateTimeFormat.DateAndTime` with a microsecond unit silently writes milliseconds, and `DateAndTimeMicros` writes the legacy converted type only. The file schema has `TIMESTAMP(MICROS, isAdjustedToUTC = true)` and the read-back value equals the written one truncated to the microsecond |
| API differences from the first plan | The row group writer takes `WriteAsync(field, values)` and the compression is a `ParquetOptions` setting; there is no `DataColumn` or `WriteColumnAsync` in 6.1.0 |
| Compression and metadata | Snappy and Zstd files round-trip; the custom key-value metadata round-trips; several row groups per file work |
| Trimming | A scratch host published with `PublishTrimmed=true` and run: Snappy and Zstd files were written and read correctly. The trimmer reports warnings in the package (`IL2070` in its reflection-based schema helpers, which the export does not call) and in `Microsoft.IO.RecyclableMemoryStream` (`IL2026` for its event source). This repository publishes no host trimmed |
| Raw ids | A test greps the bytes of every file and reads every cell: no raw user id appears |

With Docker available, these pass: the key layout, byte-exact round trip, manifest overwrite and prefix listing against S3-compatible storage, Azurite and fake-gcs-server (`UsageExportProviderTests` in `Lari.AI.Storage.Integration.Tests`; they skip when no endpoint is reachable), and the durable state stores against real MongoDB and PostgreSQL (the contract tests, `UsageExportStateStoreContractTests`). The `helm template` cases of `scripts/validate-l4ri-app.sh` cover the export keys. Not covered by automated tests: a read of the files with DuckDB (`read_parquet` with `hive_partitioning`) and a run of the export in a host with a real provider (the `usage.export` scenario of the real-test harness). The DuckDB check to run by hand once the files exist:

```sql
SELECT count(*), sum(tokens) FROM read_parquet('<root>/**/usage/v1/dataset=ledger/*/*.parquet', hive_partitioning = true);
```

The count and the token sum must equal the usage report of the same closed days.

## Limits

- One run of a tenant reads and writes one day at a time, in pages of 5,000 rows; memory does not grow with the history, but a very long first export takes as many runs of the schedule as it needs when it is interrupted.
- A consumer that globs the folders during a re-export may see old and new parts of one day together; the manifest is the consistent view.
- The ledger outbox is not exported, only rows that reached the store.
- Costs are the stored costs; after a repricing the changed days are exported again, but files of days outside the repriced interval keep the cost they had.
