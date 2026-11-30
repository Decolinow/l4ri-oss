← [Operations and deployment](index.md)

# Store read patterns and log levels

How the hot store reads are served, what the run activity gauges read, which log level each expected outcome gets, and how to check each on a running installation.

## Module enablement and configuration reads

Every request, run and tool call asks two stores which modules a tenant has enabled and what a module parameter is, so these reads are the most frequent ones of the persistence layer.

- **Index.** `GetAsync` and `UpsertAsync` of the enablement store compare the module name with the collation `en`, strength 2 (case-insensitive). MongoDB uses an index for a string comparison only when the index has the same collation, and the unique index on `(TenantId, ModuleName)` has none, so a read through the unique index alone would scan the collection. The migration also creates `ix_module_enablement_tenant_module_ci` on the same keys with that collation (not unique). The unique index stays: it guarantees one record per tenant and module and serves the list of a tenant. PostgreSQL needs nothing: both module tables are read by their primary key.
- **Read cache.** `AddLariModuleStoreCaching()` (called by the community API host after the persistence adapter) wraps `IModuleEnablementStore` and `IModuleConfigStore` with an in-process cache of reads, including the answer "not set". A write made through the process evicts the tenant at once. **Across replicas the only mechanism is the time to live**: a change made on another replica (a module disabled there, a parameter edited there) is seen after at most the TTL, so the TTL is the longest a disabled module can keep working on a replica that did not take the write. The default is 5 seconds. A tenant-aware resolver that builds clients from module configuration (vector store, graph store, embeddings) keeps its own TTL of 30 seconds (`ModuleResolutionCacheOptions.Ttl`) on top, so a parameter change reaches a rebuilt client within the sum of both in the worst case. The client it replaces is disposed after `ModuleResolutionCacheOptions.RetireGrace` (2 minutes by default), so a changed tenant configuration does not leak drivers or HTTP clients.

| Key | Default | Meaning |
|---|---|---|
| `Lari:Modules:StoreCache:Enabled` | `true` | `false` reads both stores on every call. |
| `Lari:Modules:StoreCache:TtlSeconds` | `5` | How long a read is reused. `0` disables the cache. |

Compose maps them as `LARI_MODULE_STORE_CACHE_ENABLED` and `LARI_MODULE_STORE_CACHE_TTL_SECONDS`, the chart as `api.config.moduleStoreCache.enabled` and `ttlSeconds` (0 to 300, rendered only when not the default). With several replicas see [the read cache in the replicated install](replicated-install.md#the-module-enablement-and-configuration-read-cache).

A host that composes its own services calls `services.AddLariModuleStoreCaching(options => ...)` after registering its stores; a store registered afterwards replaces the wrapper and is not cached, and a store that is not a singleton is left as it is.

## RAG document counts

`rag.documents` is a gauge of the documents of the installation by status (and by the `graph_incomplete` warning). Its counts carry no tenant, so none of the indexes of `rag_documents` (all led by the tenant or the collection) can serve them. The migration adds `ix_rag_documents_status_warning` on `(Status, Warning)`. PostgreSQL gets no index: its count is one grouped read of the whole table (`GROUP BY status, data->>'Warning'`), which an index on those values would not make cheaper (the expression forces a read of the row anyway), and the tenant-led indexes are unchanged.

## Run activity counts

The gauges `lari.runs.active` and `lari.approval.pending` already read the run store at most once per 15 seconds per process (`CachedPoll`), with four state counts and one pending-approval count per read, each an index count on `{State: 1}`. Their reads are therefore a steady poll of about one per 15 seconds, not a per-request cost.

## Checking it on a live stack

With the profiler on (`db.setProfilingLevel(2)` on the `lari` database), exercise the installation (for example with the real-world validation suite) and then:

```js
db.system.profile.find({ ns: "lari.module_enablement", planSummary: /COLLSCAN/ }).count()   // expected 0
db.system.profile.find({ ns: "lari.rag_documents",     planSummary: /COLLSCAN/ }).count()   // expected 0
db.system.profile.find({ ns: "lari.module_config" }).count()                                 // about one read per tenant, module and parameter per TTL
db.module_enablement.getIndexes()                                                            // includes ix_module_enablement_tenant_module_ci
db.module_enablement.explain().find({ TenantId: "t", ModuleName: "rag" }).collation({ locale: "en", strength: 2 })   // IXSCAN
db.rag_documents.explain().count({ Status: 1 })                                              // COUNT_SCAN or IXSCAN, not COLLSCAN
```

## Log levels

Expected outcomes are not errors: the log keeps Error, with the exception and its stack, for unexpected faults, so an alert on error logs means a defect.

| Outcome | Level |
|---|---|
| A module that is off or not configured for the tenant (run failure, tool-call failure, background dispatch) | Warning, no stack |
| A budget or provider-credit refusal (HTTP 402, already a Warning), a rate limit, a provider or request failure, a stalled stream | Warning, no stack |
| A cancellation-shaped exception in the background dispatch or the dispatched continuation (no token is available there, so it is not proven to be a cancellation) | Warning, no stack |
| A failure the runtime already logged once for the same run | Debug in the dispatch |
| A delegated child run that failed with a provider or request failure | Warning, no stack |
| Any other exception | Error with the exception |

An exception that an exception handler turns into a 4xx or 402 response (module not enabled or not configured, budget) is not logged as an Error by ASP.NET Core either: on .NET 10 the exception-handler middleware writes no Error line for an exception that a handler took, so the HTTP path needs no special handling.

The decision is shared by the web host's background dispatch and the orchestrator's continuation dispatcher (`FailureClassification` in `Lari.AI.Core.Shared.Errors`) and only changes the level of a log line: the run still ends `Failed` with its event, and metrics and the audit trail are unchanged.
