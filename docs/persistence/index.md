← [Documentation home](../README.md)

# Persistence adapters

Lari.AI keeps persistence contracts in Core and provides backend adapters as
optional packages. Install the packages needed by the host and provision their
external services separately. These adapters store structured records and
vectors; for opaque files and blobs, see [Storage](../storage/index.md).

## Package map

| Package | Backend | Responsibility |
| --- | --- | --- |
| `Lari.AI.Persistence.MongoDB` | MongoDB | General Core stores for agents, runs, conversations, identity, settings, budgets, secrets, placeholders, prompts, skills, module configuration, capability bindings, usage accounting, full-text memory and durable CLI-agent approval/session stores. Module enablement, security audit, embedding-pricing overrides the tenant storage preference store and the failed-login counters (`ILoginAttemptStore`, `MongoLoginAttemptStore`, TTL-expired) are opt-in registrations. Registers the `mongodb` persistence module as Core. |
| `Lari.AI.Persistence.MongoDB.Rag` | MongoDB | Optional RAG collection and document catalog, plus the RAG policy store. Requires `Lari.AI.Persistence.MongoDB` to register the shared `IMongoDatabase` first. |
| `Lari.AI.Persistence.MongoDB.Integrations` | MongoDB | Optional managed integration catalog, memory policy/audit stores and the memory policy-template and ranking-policy stores. Requires the base MongoDB package. |
| `Lari.AI.Persistence.PostgreSql` | PostgreSQL | Core-store adapter for agents, runs, conversations, identity, authentication, settings, budgets, usage ledgers, secrets, catalogs, module stores, full-text memory, CLI approvals and sessions. Opt-in: memory policy-template and ranking-policy stores, the RAG policy store and the tenant storage preference store. The RAG catalog with its cleanup tasks, the managed integration catalog, memory governance and the failed-login counters have their own registrations (`AddLariPostgresRagCatalogStore()`, `AddLariPostgresIntegrationCatalogStore()`, `AddLariPostgresMemoryGovernanceStores()`, `AddLariPostgresLoginAttemptStore()`), all called by the reference host. |
| `Lari.AI.Distribution.Redis` | Redis | Coordination only, never persistence: distributed locks with fencing, run cancellation flags, the run event bus, run step idempotency, the distribution claim replay store, skill activation and the failed-login counter. Redis is not a provider of `Lari:Persistence:Provider`. |
| `Lari.AI.VectorStorage.Qdrant` | Qdrant | Vector-store adapter for retrieval and memory. Supports named instances for separately routed capabilities. |
| `Lari.AI.VectorStorage.InMemory` | Process memory | In-process vector store for local use and tests; data is not durable across restarts. |
| `Lari.AI.Graph.Neo4j` | Neo4j | Optional graph and memory adapter. Supports named instances for separately routed capabilities. |

### Registration entry points and module ids

| Package | Entry point | Module id (category) |
| --- | --- | --- |
| `Lari.AI.Persistence.MongoDB` | `AddLariMongoPersistence(connectionString, databaseName)`, opt-in `AddLariMongoStoragePreferenceStore()`, `AddLariMongoUserMediaRecordStore()` (collections `user_media` and `user_media_leases`, the index of the [user media store](../storage/user-media.md)) and `AddLariMongoLoginAttemptStore()`, and `RunLariApiMongoMigrationsAsync()` on the built provider (creates the collections and indexes of every registered store before the host bootstraps its data) | `mongodb` (Persistence, core; `HostConfigurationKey` `ConnectionStrings:Mongo`); the login attempt store uses the `login_attempts` collection with a TTL index; the storage preference store uses the `storage_preferences` collection |
| `Lari.AI.Persistence.MongoDB.Rag` | `AddLariMongoRagCatalogStore()`, `AddLariMongoRagPolicyStore()` | `mongodb-rag` (Persistence, from the catalog call); declares the `rag_collections`, `rag_documents` (indexes on `(TenantId, CollectionId)` and `(TenantId, Status, UpdatedAt)`, the latter serves status listings for ingestion recovery, and a partial unique index on `(CollectionId, ContentHash)` that keeps one document per content in a collection, created by the migration step, not by the module requirement) `rag_cleanup_tasks` and `rag_document_contents` (the extracted text of each document, kept apart from its record; index on `(TenantId, CollectionId)`) collections and indexes (`AddLariMongoRagCatalogStore()` also registers the durable cleanup-task store `IRagCleanupStore`; unique index on `(TenantId, _id)` and an index on `(TenantId, CreatedAt)`); the policy store uses the `rag_policies` collection and its index is created by the migration service |
| `Lari.AI.Persistence.MongoDB.Integrations` | `AddLariMongoIntegrationCatalogStore()`, `AddLariMongoMemoryGovernanceStores()`, `AddLariMongoMemoryPolicyStores()` | none; the policy stores use the `memory_policy_templates` and `memory_ranking_policies` collections |
| `Lari.AI.Persistence.PostgreSql` | `AddLariPostgresPersistence(connectionString)`, opt-in `AddLariPostgresMemoryPolicyStores()`, `AddLariPostgresRagPolicyStore()`, `AddLariPostgresStoragePreferenceStore()`, `AddLariPostgresRagCatalogStore()`, `AddLariPostgresIntegrationCatalogStore()`, `AddLariPostgresMemoryGovernanceStores()` and `AddLariPostgresLoginAttemptStore()` | `postgresql` (Persistence, core) from the first call; the opt-in calls add no module |
| `Lari.AI.Distribution.Redis` | `AddLariRedis*` (see [Redis registration](#redis-registration)) | `redis-eventbus` (EventBus), `redis-lock` (Cache); the reference host adds its own `redis` module (Cache, "Redis (locks and cache)") |
| `Lari.AI.VectorStorage.Qdrant` | `AddLariQdrantVectorStore(...)` | `qdrant` plus one id per named instance |
| `Lari.AI.VectorStorage.InMemory` | `AddLariInMemoryVectorStore()` | `in-memory-vector` |
| `Lari.AI.Graph.Neo4j` | `AddLariNeo4jMemory(...)` | `neo4j` plus one id per named instance |

The `mongodb`, `postgresql`, `redis` and `redis-*` modules take their connection from the
host's startup registration, not from `Modules:{id}:*`. The `mongodb` and
`redis*` descriptors declare their `ConnectionString` (and, for MongoDB,
`Database`) as read-only module parameters, so module administration shows them
but refuses edits. The descriptor stores the startup value as the parameter's
`DefaultValue`, and the module-parameters admin route
(`GET /api/admin/modules/{name}/parameters`) returns declared defaults without
masking, even when the parameter is a secret. Until that changes, keep passwords
out of the connection string where the host can supply them separately, and
treat access to module administration as access to that string. Qdrant and
Neo4j parameters are described in
[Vector and graph storage](vector-and-graph-storage.md).

`ModuleDescriptor.IsCore` controls whether the module can be disabled through
the module administration API. It does not mean that every package implements
every Core store contract; optional packages (RAG catalogs, integrations and
memory governance) are separate. `AddLariPostgresPersistence` registers the
Core stores listed below. The MongoDB base extension does not register module
enablement, security-audit or embedding-pricing-override stores; use its
opt-in methods when those records need MongoDB durability. See
[Modules](../modules/index.md) for enablement and
[Ports and Store Interfaces](../core/ports-and-interfaces.md) for the contracts.

## MongoDB

Register the base package before its optional catalogs:

```csharp
services.AddLariMongoPersistence(
    "mongodb://localhost:27017",
    "LariAI");

// Optional; each package is needed only when its contracts are used.
services.AddLariMongoRagCatalogStore();
services.AddLariMongoRagPolicyStore();
services.AddLariMongoIntegrationCatalogStore();
services.AddLariMongoMemoryGovernanceStores();
services.AddLariMongoMemoryPolicyStores();
```

Smaller opt-in MongoDB registrations exist for hosts that mix backends:
`AddLariMongoModuleEnablementStore`, `AddLariMongoSecurityAuditStore`,
`AddLariMongoLoginAttemptStore` (failed-login counters and lockouts that survive a restart, collection `login_attempts`),
`AddLariMongoStoragePreferenceStore` (tenant storage-provider preferences,
collection `storage_preferences`; see
[Admin and tenant preferences](../storage/admin-and-preferences.md#preference-store))
and `AddLariMongoEmbeddingPricingOverrideStore`; each reuses the shared client
registered by `AddLariMongoPersistence`. These stores are not registered by
the base extension.

The memory governance registrations (`AddLariMongoMemoryGovernanceStores()`, `AddLariPostgresMemoryGovernanceStores()`) also register the durable state of the memory vector tier: the vector job queue (the outbox of failed vector writes and the jobs of a re-embedding or backfill; MongoDB collection `memory_vector_jobs`, PostgreSQL table `lari_memory_vector_jobs`) and the embedding state of each tenant (the recorded embedding profile, its generation and the current run; MongoDB collection `memory_embedding_states`, PostgreSQL table `lari_memory_embedding_states`). Jobs hold identifiers, counters and error codes, never memory content. Without these registrations the host keeps both in memory and loses them on restart. The vector collections themselves are named `lari_memory_t_<hash>` and `lari_memory_t_<hash>_g<N>` per tenant and generation (see [Embeddings and the vector tier](../core/budgets-memory-identity.md#embeddings-and-the-vector-tier)).

### The reference host

Which store the host uses is chosen with `Lari:Persistence:Provider` (`mongodb`, `postgresql`, `memory`); the comparison, the coverage per provider and the role of Redis as locks and cache are in [Persistence providers](providers.md).

The community API host (`Lari.AI.Api`) registers all of the above when
`ConnectionStrings:Mongo` is set (the Compose and Helm installs set it), so users, module configuration, secrets, agents, chat
sessions and run history survive a restart; `Lari:Persistence:Mongo:Required` makes a missing connection string a startup
error and `Lari:Persistence:Mongo:Database` (default `lari`) names the database. It runs the collection migrations
before its bootstrap instead of as a hosted service, adds a `mongodb` readiness check (`/health/ready`), and
registers Redis (when configured next to any provider) only for locks and cancellation flags. The list of what it holds and what stays in memory, the Compose service and the
overlays are in the [Api README](../../Lari/Lari.AI.Api/README.md#persistence).

The MongoDB memory audit store persists the writing agent (`MemoryAuditEntry.AgentId`, absent on rows written earlier) and answer
`GetWriteEntryAsync(tenantId, memoryId)`; the MongoDB audit collection (`memory_audit_log`) gains an index on `(TenantId, MemoryId)`. It also implements `RedactSearchDetailsAsync`, which rewrites the `Detail` of search entries to `[redacted]` and sets `DeletedAt` (a MongoDB `UpdateMany`), for user erasure and retention. Their policy stores list
agent-scoped policies with a retention value next to the tenant-wide ones (`ListWithRetentionAsync`), which the retention sweep uses to enforce agent-scoped
retention (see [memory governance](../core/budgets-memory-identity.md#memory-governance)).

`AddLariMongoMemoryPolicyStores()` makes the memory policy templates
(`memory_policy_templates`) and the tenant/agent ranking policies
(`memory_ranking_policies`) durable and shared between replicas. It replaces the
process-local defaults of `AddLariInMemoryMemoryDefaults()` whichever is called
first. Tenant ids are normalized (trimmed, lower case) in the document keys, so
the same policy id under two tenants stays two documents; the ranking-policy
collection has a unique `(TenantKey, AgentKey)` index and a tenant without a
stored policy gets the default, which is not written on read. The migration
creates the indexes at host start.

`AddLariMongoRagPolicyStore()` (in `Lari.AI.Persistence.MongoDB.Rag`) does the
same for RAG policy templates (`rag_policies`, same key design, index
`(TenantKey, Name)`); `MongoRagPolicyStoreRestartTests` and
`MongoRagPolicyStoreRegistrationTests` cover restart, tenant isolation and DI
precedence.

The base package owns general framework stores and the `mongodb` module
registration. RAG catalog data and managed integration/governance data are
separate packages so hosts can choose them independently. The optional
registrations require the base package's Mongo client/database and should not
be treated as separate database connections. The generation usage store stamps the
record time when the caller gives none, so every spend row falls inside a budget window.

Each registered `IMongoCollectionMigration` runs sequentially during host
startup, before the host begins accepting traffic. An index/collection
migration failure prevents startup; only store extensions that are registered
participate in this migration service.

Full-text memory on MongoDB (`$text`) returns the normalised text score, `raw / (raw + 1)` in [0, 1), as the result score, so it is comparable with the other memory tiers.

### MongoDB timestamps

The driver stores a `DateTimeOffset` as the sub-document `{ DateTime (UTC, milliseconds), Ticks (of the local clock reading), Offset (minutes) }`, and MongoDB compares sub-documents field by field. Sorting by instant works whatever the offset, but two readings of one instant differ in `Ticks`, so an inclusive or exclusive time bound, an equality on a date field and a keyset-cursor tie-break are only exact when every stored value and every query value is in UTC.

`LariMongoSerialization.Configure()` (called by `AddLariMongoPersistence`; call it yourself before building a store by hand) registers one serializer, `UtcDateTimeOffsetSerializer`, for every `DateTimeOffset` and `DateTimeOffset?` of the process. It writes the same document shape as the driver, always as the UTC reading (`Ticks` in UTC, `Offset` 0), and does the same for the values of filters and updates, so no store converts by hand and a caller can pass any offset. A value read back has offset `+00:00`; the instant is unchanged. Documents written earlier with another offset read as the same instant (`Ticks` and `Offset` are read at full precision).

| Case | Behaviour |
|---|---|
| Default | The serializer is the process-wide one (`LariMongoSerialization.DateTimeOffsetMode` is `Global`). |
| Something already used the driver's default `DateTimeOffset` serializer before `Configure()` ran | The driver refuses a second registration, so the same serializer is attached to the `DateTimeOffset` members of the `Lari.AI.*` document types (`LariTypesOnly`); the host's own types keep theirs. |
| The host registers its own serializer | `LariMongoSerialization.Configure(new LariMongoSerializationOptions { StoreDateTimeOffsetAsUtc = false })` before anything else leaves `DateTimeOffset` alone (`Disabled`). Only `MongoBackgroundActionStore` stays exact then, because it also converts by hand. |

The first call to `Configure` decides; later calls do nothing. It throws `InvalidOperationException` when the driver already holds another serializer for `Guid` (other than the standard representation), `JsonElement` or `object`, because the Lari.AI documents have no narrower fallback for those: call it before anything uses the MongoDB serializers.

Documents stored before the serializer with a non-UTC offset cannot be fixed by it for queries that compare the whole field: a bound exactly on such a document, and a keyset cursor taken from one (page size one can then return the same row again), may be misjudged. Sorting by instant and windows between distinct instants are right. `LariMongoDateNormalization.NormalizeAsync(database, collection, fields)` rewrites the fields once (`Ticks` shifted to UTC, `Offset` 0; the instant does not change; documents already in UTC are not touched; it can be repeated):

| Collection | Date fields |
|---|---|
| `agentVersions`, `agents` | `Agent.CreatedAt`, `CreatedAt` |
| `agent_overrides` | `UpdatedAtUtc` (UTC `DateTime`; the tenant overrides of host-defined agents) |
| `agent_runs` | `CreatedAt`, `StartedAt`, `CompletedAt`, `LastHeartbeatAt` |
| `run_steps` | `Timestamp` |
| `run_checkpoints` | `UpdatedAt` |
| `run_step_idempotency` | `CreatedAt`, `CompletedAt` |
| `run_artifacts` | `CreatedAt` |
| `agent_run_events` | `Timestamp` |
| `background_actions` | `RequestedAt`, `ExpiresAt`, `DecidedAt`, `StartedAt`, `FinishedAt`, `NextAttemptAt`, `LeaseExpiresAt`, `RetainUntil` |
| `chat_sessions`, `chat_messages` | `CreatedAt` |
| `lari_embedding_usage`, `lari_generation_usage` | `Timestamp` |
| `embedding_pricing_overrides`, `system_settings`, `tenants`, `tenant_memberships`, `user_preferences`, `module_config`, `module_enablement`, `capability_backend_bindings`, `storage_preferences`, `prompts`, `skills`, `secrets`, `memories`, `placeholders`, `memory_policies`, `rag_collections`, `rag_policies`, `rag_cleanup_tasks`, `api_tools`, `mcp_servers` | `CreatedAt`, `UpdatedAt` where the record has them, and `LastDiscoveredAt` on `mcp_servers` |
| `memory_audit_log` | `Timestamp`, `DeletedAt` |
| `security_audit_log` | `Timestamp` |
| `rag_documents` | `CreatedAt`, `UpdatedAt`, `ClaimExpiresAt`, `NextAttemptAt` |

Only the collections whose queries compare a date matter in practice: the usage ledgers, `chat_sessions`, `agent_runs`, `run_step_idempotency`, `run_artifacts`, `rag_documents`, `memory_audit_log` and `background_actions`; the others are only sorted, and a sort by instant is right either way. The CLI approval and session stores, the sign-in codes and the authentication sessions store a native BSON date (`DateTime`), which has no offset, and are not affected. The shared contract tests cover the in-memory, MongoDB and PostgreSQL stores; `MongoUtcTimestampTests` (in `Lari.AI.Persistence.Integration.Tests`) writes and queries the same instants through several offsets against a real MongoDB for the embedding and generation usage ledgers, the chat session pages, the run stale-heartbeat bound, the memory audit bound and the RAG claim, and reads legacy documents and normalizes them. Without the serializer five of its seven tests fail.

## PostgreSQL coverage

```csharp
services.AddLariPostgresPersistence("Host=localhost;Database=lari;Username=lari;Password=<secret>");
```

Keep the connection string in the host's secret mechanism.

`AddLariPostgresPersistence(connectionString)` registers the full Core store set, one table per store (`lari_*`, created on first use):

| Area | Contracts |
| --- | --- |
| Agents and runs | `IAgentRegistry` (also usable as `IMutableAgentRegistry`), `IAgentOverrideStore` (tenant customizations of host-defined agents: MongoDB `agent_overrides`, PostgreSQL `lari_agent_overrides`, otherwise memory), `IRunStore`, `IRunCheckpointStore`, `IRunStepIdempotencyStore`, `IRunArtifactStore`, `IAgentRunEventStore` |
| Conversations | `IChatSessionStore`, `IChatMessageStore` (deleting a session removes its messages in the same statement; an upsert cannot move a session to another tenant) |
| Identity | `IUserAccessStore`, `ITenantStore`, `ITenantMembershipStore`, `IAccessProfileStore` (the custom access profiles of a tenant, with a `Version` for optimistic concurrency: MongoDB collection `access_profile_definitions` with unique indexes on tenant and id and on tenant and name key, because the collection `access_profiles` already holds the user accounts; PostgreSQL table `lari_access_profiles`, primary key tenant and id, unique tenant and name key, one JSONB document; the built-in profiles are code and never stored, and Redis never stores profiles. A membership keeps its `ProfileIds` and the host-level `Permissions`, and its store answers which memberships hold a profile), `IUserPreferencesStore` (per-user display preferences: collection `user_preferences`, unique on tenant and user; table `lari_user_preferences`, primary key tenant and user, one JSONB document), `IAuthenticationSessionStore`, `IExternalSignInCodeStore`, `ISecurityAuditStore` |
| Settings and secrets | `ISystemSettingsStore`, `IGlobalSystemSettingsStore`, `ISecretStore` |
| Catalogs | `IPromptCatalog`, `ISkillCatalog`, `IPlaceholderRegistry` |
| Modules | `IModuleEnablementStore`, `IModuleConfigStore`, `ICapabilityBackendBindingStore` |
| Billing | `IBudgetStore`, `IEmbeddingUsageStore`, `IGenerationUsageStore`, `IEmbeddingPricingOverrideStore` |
| Memory | `IMemoryBackend` (`fulltext`, PostgreSQL `tsvector` + GIN, any-term matching; the score is the normalised `ts_rank`, `rank / (rank + 1)` in [0, 1)) |
| CLI agents | `ICliApprovalStore`, `ICliSessionStore` (see [CLI agents](../runtime/cli-agents.md)) |

Four stores are opt-in, so existing PostgreSQL hosts see no schema change on upgrade: `AddLariPostgresStoragePreferenceStore()` registers `IStoragePreferenceStore` (`lari_storage_preferences`, keyed by the normalized tenant and usage; see [Admin and tenant preferences](../storage/admin-and-preferences.md#preference-store)), `AddLariPostgresMemoryPolicyStores()` registers `IMemoryPolicyTemplateStore` (`lari_memory_policy_templates`) and `IMemoryRankingPolicyStore` (`lari_memory_ranking_policies`), and `AddLariPostgresRagPolicyStore()` registers `IRagPolicyStore` (`lari_rag_policies`). Both need the `NpgsqlDataSource` that `AddLariPostgresPersistence` registers and win over `AddLariInMemoryMemoryDefaults()` in either call order. `tenant_id` holds the normalized tenant (trimmed, lower case; the original stays in the JSONB), so tenant ids differing by case or whitespace address the same rows and the same policy id under two tenants is two rows. A tenant without a ranking policy gets the default, which is not written on read; an agent without an override gets the tenant policy. The tables are created on first use (`CREATE TABLE IF NOT EXISTS`, idempotent), so there is no separate migration step.

Four more registrations cover what earlier versions kept in memory on this provider (their PostgreSQL and MongoDB test classes run against real databases, and the in-memory arms and the JSON round trips of the records in `PostgresRecordRoundTripTests` have their own tests; a table set created on first use; the Helm chart bundles no PostgreSQL, the operator brings the database): `AddLariPostgresRagCatalogStore()` registers `IRagCatalogStore` (`lari_rag_collections`, `lari_rag_documents`) and `IRagCleanupStore` (`lari_rag_cleanup_tasks`), `AddLariPostgresIntegrationCatalogStore()` registers `IIntegrationCatalogStore` (`lari_api_tools`, `lari_mcp_servers` and `lari_mcp_server_tools`, the table that maps a server's exposed tool names to the server), `AddLariPostgresMemoryGovernanceStores()` registers `IMemoryPolicyStore` (`lari_memory_governance_policies`) and `IMemoryAuditStore` (`lari_memory_audit_log`) and `AddLariPostgresLoginAttemptStore()` registers `ILoginAttemptStore` (`lari_login_attempts`). Each replaces an earlier registration of its port. A record is a JSONB document under the columns the queries use; a field that a statement conditions on or changes in place is a real column and is authoritative (the ingestion claim of a RAG document and its progress, the failure count and error of a cleanup task, the redaction columns of an audit entry), and the store overlays those columns on the stored JSON when it reads. A record id belongs to one tenant: an upsert whose id exists under another tenant throws `UnauthorizedAccessException`, as the MongoDB stores do (the tenant is compared as given, not normalized). The ingestion claim is one `UPDATE ... RETURNING`, so two replicas cannot both win a document; deleting a collection deletes its documents and the collection in one transaction. An exposed tool name is unique per tenant: two tenants may expose the same name, and an MCP tool name that another server of the tenant already exposes keeps pointing at that server. The login counter keeps an entry for 15 minutes after its last write, or until a lockout ends if that is later; a read ignores an expired row and one write in 64 deletes a batch of expired rows. `MongoIntegrationCatalogStore` had a globally unique index on the exposed name, which stopped two tenants from exposing the same tool name; its migration now drops that index (`ExposedName_1`) and creates a unique `(TenantId, ExposedName)` index.

`AddLariPostgresTokenAndWebhookStores()` registers `IPersonalAccessTokenStore` (`lari_personal_access_tokens`: a unique hash, the revocation and last-use columns authoritative over the JSON document, and a revoke that is one conditional `UPDATE`) and `IWebhookStore` (`lari_webhook_subscriptions` and `lari_webhook_deliveries`; a due delivery is leased by one `UPDATE ... RETURNING` over rows locked with `FOR UPDATE SKIP LOCKED`, and deleting a subscription deletes its deliveries in one transaction). The reference host calls it with the PostgreSQL persistence. These two stores have no contract tests against a real database yet.

The OAuth sign-in of remote MCP servers ([MCP servers](../runtime/mcp-servers.md#oauth-sign-in)) keeps its state next to the integration catalog, so `AddLariPostgresIntegrationCatalogStore()` and `AddLariMongoIntegrationCatalogStore()` also register `IMcpOAuthStore`: `lari_mcp_oauth_connections`, `lari_mcp_oauth_attempts` and `lari_mcp_oauth_registrations` in PostgreSQL (created on first use) and `mcp_oauth_connections`, `mcp_oauth_attempts` and `mcp_oauth_registrations` in MongoDB (indexes created by the migration step). A connection is unique per tenant, server and subject; a pending attempt is unique per tenant and state hash, one per server, and is consumed by a single atomic delete (`DELETE ... RETURNING`, `FindOneAndDelete`), so two replicas cannot both complete a callback. No row holds a token: the tokens are a tenant secret in the secret store. Without a durable registration the in-memory store is used (single node). The shared contract `McpOAuthStoreContractTests` has run for the in-memory store only; the two durable arms compile and have not been run against a real database.


Chat messages carry a per-session `seq` identity column (`lari_chat_messages.seq`); history is read in `(created_at, seq)` order, so messages written in the same instant keep their insertion order. Adding the column rewrites the table and takes an exclusive lock once, at the first start after the upgrade; messages stored earlier are numbered in physical order, so old messages with equal timestamps keep a stable but arbitrary order.

Chat-session deletion differs by adapter. PostgreSQL deletes the session and its
messages in one data-modifying statement. MongoDB deletes the session, its
messages and its message counter in sequential collection operations,
without a cross-collection transaction, but the delete is idempotent and
repairs itself: it removes the messages first (all of them when the session
belongs to the caller's tenant, otherwise only the caller's own tenant rows, so
the orphans of a half-finished delete are cleaned without touching another
tenant), then the session, and the counter last, and only when no session with
that id exists in any tenant. A failure at any step leaves a state that a retry
of `DeleteAsync` completes; an unknown id is a no-op. A message appended
concurrently after the message delete can survive, so writers must not append
to a session that is being deleted. Store-level atomicity does not create a
transaction across unrelated Core stores or providers.

The memory table carries a `created_at` column (with an index on `(tenant_id, created_at)`) so the retention sweep can list expired memories from the backend itself (`IExpirableMemoryBackend`) instead of from an audit trail that an in-memory audit store loses on restart. The first start after the upgrade adds the column and fills it for existing rows from the `CreatedAt` property of their JSON document; later starts leave it alone, and a row whose JSON has no valid `CreatedAt` keeps a null column and is never listed as expired.
Run artifact records (`lari_run_artifacts`, and `run_artifacts` on MongoDB, with a unique key on tenant, run and file id) are the metadata and access records of the files a CLI run produced (`IRunArtifactStore`, in `Lari.AI.Core`): tenant, run, file id, name, workspace path, size, SHA-256, owner user, session and creation time. They hold no file content, which stays in the host's file store, and the persistence packages do not reference `Lari.AI.Storage`; the records expire with the files (`RunArtifactCleanupService`, `Runtime:Tools:UploadRetentionHours`). The same contract suite runs in memory and against MongoDB and PostgreSQL; there is no Redis adapter, and Redis holds no persistent state at all.

Run-step idempotency rows (`lari_run_step_idempotency`, and `run_step_idempotency` on MongoDB, which also indexes `CompletedAt`) hold the bounded tool result and are removed by `IRunStepIdempotencyStore.RemoveExpiredAsync` (completed rows only). The optional hosted service `RunStepStoreCleanupService` calls it on a schedule when `Runs:StepStore:CleanupEnabled` is true (off by default; `RetentionDays` 7, `CleanupIntervalMinutes` 60).

Deleting a conversation (`DELETE api/lari/sessions/{id}`) also deletes its runs (`IRunStore.DeleteBySessionAsync`, including the delegated child runs) and every run event of the session (`IAgentRunEventStore.DeleteBySessionAsync`, including the native events of the child runs); the in-memory, MongoDB (`agent_runs`, `agent_run_events`) and PostgreSQL (`lari_agent_runs`, `lari_agent_run_events`) stores implement it. The usage ledger is a separate store and keeps its rows, which hold tokens, cost and ids but no conversation text. Run steps (`run_steps`, `lari_run_steps`) carry no run id and are not removed by the cascade. The hosted service `RunHistoryRetentionService` deletes conversations whose last message is older than `Runs:Retention:RetentionDays` (180 by default; pinned ones are kept), and finished runs and run events older than the same limit, in batches of `Runs:Retention:BatchSize` (500) every `Runs:Retention:CleanupIntervalMinutes` (360); `Runs:Retention:Enabled=false` turns it off. Active runs are never removed, and a conversation with an active run or a run that finished within the limit is kept. `RetentionDays` must be at least 1. A tenant overrides the limit with `Runs:Retention:Tenants:{tenantId}:RetentionDays`, or keeps its data with `Runs:Retention:Tenants:{tenantId}:Enabled=false`; tenants come from `ITenantStore` and from these keys. While an override that keeps data longer than the default names a tenant the catalog does not have, the sweep removes nothing and logs an error (a shorter one only logs a warning). The step records, checkpoints and artifact records of a removed run are removed with it. An unknown key or unreadable value in the section stops the host at startup, so nothing is deleted.

Submitted generation jobs (image, video, avatar) are kept in `IGenerationJobLedger` (in memory by default, `lari_generation_jobs` in PostgreSQL and `lari_generation_jobs` in MongoDB): the number of reference images survives a restart or another instance fetching the result, and `ListPendingAsync` lists the jobs whose result was never fetched. A job also keeps the quantity it asked for (seconds of video or avatar, number of images; `quantity` in PostgreSQL, `Quantity` in MongoDB) and the provider data of its handle, encrypted with `ISecretEncryptionService` (never plain text, never logged, and only stored when the host has an encryption service); the data is dropped when the job closes (fetched, failed or unknown) or at its expiry (`Lari:Billing:GenerationJobs:ProviderDataRetentionHours`, default 72). PostgreSQL adds the columns with `ALTER TABLE ... ADD COLUMN IF NOT EXISTS` and MongoDB reads an older document with the new fields empty, so no migration step is needed. `IPendingGenerationJobCostService` prices the pending jobs with the price in force and the quantity. The overdue-job sweep is off by default (`Lari:Billing:GenerationJobs:Enabled=true`; `PollIntervalMinutes` 15, `MinAgeMinutes` 120, `UnknownAfterHours` 48, `BatchSize` 50): it asks the tenant's provider client about each overdue pending job, fetches a finished one through the cost-recording client, closes a failed one as failed, and closes one it cannot resolve in time as unknown. Generation usage rows keep the measures of the call (`Measure`, an additive field of the JSON document in both durable stores, so no migration is needed); a row stored without a price is replaced by priced rows when the repricing action runs after the price exists. Rows written before the field existed cannot be repriced.


Usage analytics reads the session list and the embedding-usage ledger by keyset (`ListPageAsync`, cursor `UsagePageCursor(Timestamp, Id)`; see [Billing and pricing](../core/billing-and-pricing.md#usage-analytics)). The MongoDB and PostgreSQL ledger and session stores implement it with an indexed range query, so equal timestamps are neither repeated nor skipped. Indexes added for it: MongoDB `lari_embedding_usage` `ix_tenant_timestamp_id` `(TenantId, Timestamp, Id)` and `chat_sessions` `ix_tenant_created_id_desc` `(TenantId, CreatedAt desc, Id desc)` (created by the migration, idempotent); PostgreSQL `ix_lari_embedding_usage_page` on `lari_embedding_usage (tenant_id, recorded_at, id)` and `ix_lari_chat_sessions_page` on `lari_chat_sessions (tenant_id, created_at DESC, id DESC)` (created with `CREATE INDEX IF NOT EXISTS` when the store first runs; a table with many rows builds them inside that call, so on a very large existing table create them beforehand with `CREATE INDEX CONCURRENTLY`). The PostgreSQL `recorded_at` and `created_at` columns keep microseconds, so the cursor timestamp is truncated to microseconds before the comparison. The new indexes add write cost to the ledger and session writes.

Records are JSONB with indexed lookup columns. The generation usage store stamps the record time when the caller gives none. Guarantees match the MongoDB package and are checked by integration tests against a real PostgreSQL (the full PostgreSQL class set and the cross-store storage preference and tenant tests run against postgres:17; other PostgreSQL versions, concurrent multi-node use and large data volumes are not covered): tenant isolation on every read, atomic compare-and-set for run transitions, tool-approval decisions, single-use sign-in codes and idempotency keys (row locks or `ON CONFLICT`), and expiry of sessions and codes. The optional stores below the table are all covered; nothing the reference host persists is left in memory on this provider.

## Run history search (`IRunStore.SearchAsync`)

`IRunStore.SearchAsync(RunSearchQuery)` is a **required** member of the run store port (a store that cannot answer must not compile and a decorator must forward it), with `CountChildRunsAsync` and `GetFilterChoicesAsync` beside it; `ListByOwnerAsync` was deleted. The query is tenant-scoped and every filter is optional: owner, agent id, stored agent name (exact), states, a half-open creation period, text, session, provider and model, `IncludeChildren` (default **true**: delegated child runs are listed with their parent; the approvals inbox keeps its own `ListByStateAsync`), a keyset cursor, a limit of 1 to 100 and a sort (`CreatedDesc`, `CreatedAsc`, `DurationDesc`). Every sort ends with the creation time and the run id, the page asks for one row more than the limit to know whether another exists, and a cursor is the position after the last row, so a run that arrives between two pages is neither repeated nor skipped. The host turns the position into an opaque, signed token (see [`GET /api/lari/runs`](../api/index.md#get-apilariruns)).

`AgentRun` carries two fields written once at creation (including delegated children): `AgentName` (the agent's name, cut to 120 characters) and `InputPreview` (the first 200 characters of the plain user message, white space collapsed). **There is no migration**: a run created before the fields exist has neither, shows as an unknown agent once its agent is deleted and is not found by the text search. The text search is a case-insensitive literal "contains" over `InputPreview` only (not word search, not the output): an ordinal ignore-case `Contains` in memory, an escaped case-insensitive regular expression in MongoDB and `ILIKE` with escaped wildcards in PostgreSQL. `AgentRun.HadApproval` is set by `SetToolCallCheckpointAsync` the first time a checkpoint waits for or holds an approval decision and stays set after the checkpoint is cleared (the run history shows it as `hasApproval`).

The duration sort uses one definition (`RunLabels.DurationOf`): the end minus the start (the creation time when no start was recorded), runs that have not ended last. MongoDB computes it in an aggregation over the stored ticks, PostgreSQL in a subquery over the JSON fields.

The count is bounded and tenant-scoped, never the collection-wide estimate: `Exact` stops at 10,000 and `Estimate` (flagged approximate) at 100,000.

| Store | Indexes (all led by the tenant) |
|---|---|
| MongoDB `agent_runs` | `ix_agent_runs_tenant_created_id` (CreatedAt desc, Id desc), `ix_agent_runs_tenant_owner_created`, `ix_agent_runs_tenant_agent_created`, `ix_agent_runs_tenant_agentname_created`, `ix_agent_runs_tenant_state_created`, `ix_agent_runs_tenant_session`, `ix_agent_runs_tenant_parent`; the older `State` and `State` + `LastHeartbeatAt` indexes stay (abandoned-run recovery). The old `ix_agent_runs_tenant_created` and the partial `ix_agent_runs_owner_recent` (top-level runs only) are dropped when the store starts: the first is a prefix of the new first index and the second could not serve a list that includes children |
| PostgreSQL `lari_agent_runs` | the same shapes as expression indexes over the JSON document (`ix_lari_agent_runs_tenant_created_id`, `..._tenant_owner_created`, `..._tenant_agent_created`, `..._tenant_agentname_created`, `..._tenant_state_created`, `..._tenant_session`, `..._tenant_parent`) and a `pg_trgm` GIN index on the preview (`ix_lari_agent_runs_preview_trgm`). The table and the indexes are created on first use; the trigram index sits in a guarded block, so a database that does not allow `CREATE EXTENSION pg_trgm` keeps working (the text search then reads the rows the other filters left). Expression indexes mean no column was added and rows that exist already are indexed |

The shared contract tests (`RunStoreContractTests`) run every filter alone and combined, tenant isolation, children in and out, the cursor with equal times and with runs arriving between pages, the three sorts, the count modes, the text rules, the child counts and the filter choices against the in-memory store everywhere and against MongoDB and PostgreSQL where Docker runs (`MongoRunStoreContractTests`, `PostgresRunStoreContractTests`). The filters, sort and pipelines of MongoDB and the SQL of PostgreSQL are also pinned offline (`MongoRunSearchTests`, `PostgresRunSearchTests`).

## Redis registration

Redis code lives in `Lari.AI.Distribution.Redis` and is registered by capability; each `AddLariRedis...` method can be used
independently, and the shared `IConnectionMultiplexer` registration is reused when several methods receive the same
service collection. Redis is coordination, never persistence: nothing a host needs after a restart is stored there. Common choices are:

```csharp
services.AddLariRedisDistribution("localhost:6379");   // lock service + run cancellation store, no descriptors
services.AddLariRedisEventBus("localhost:6379");
services.AddLariRedisRunStepStore("localhost:6379");
```

`AddLariRedisRunStepStore` registers `RedisRunStepIdempotencyStore`, so a tool-call step cannot run twice on two nodes when run coordination lives in Redis. Each row is a hash that Redis expires after seven days; `RemoveExpiredAsync` scans the store's keys by prefix for an earlier cutoff.

| Method | Registers |
| --- | --- |
| `AddLariRedisDistribution(connectionString, configure?)` | `IDistributedLockService` and `IRunCancellationStore`, without module descriptors: what a host wants whenever Redis is configured. Also the bounds of the bus and of the lock counters (`RedisEventBusOptions`, validated here) and the memory probe. |
| `AddLariRedisEventBus(connectionString, configure?)` | `IRunEventBus` and `IRunEventFeed` over one `RedisRunEventBus` (module `redis-eventbus`), with the options and the memory probe. |
| `AddLariRedisSequenceAllocator(connectionString, configure?)` | `IRunEventSequenceAllocator` over `RedisRunEventSequenceAllocator`: the shared counter that every process publishing on a run's stream draws from. Redis only, by design. |
| `AddLariRedisDistributedLock(connectionString)` | `IDistributedLockService` (module `redis-lock`). |
| `AddLariRedisRunCancellationStore(...)`, `AddLariRedisRunStepStore(...)` | `IRunCancellationStore`, `IRunStepIdempotencyStore`. |
| `AddLariRedisClaimReplayStore(connectionString)` | `IClaimReplayStore` (`RedisClaimReplayStore`), the shared one-time registry of distribution tenant-claim nonces; infrastructure registration with no module descriptor. Keys `lari:claim-replay:{scope}:{nonce}` are written with one atomic `SET NX PX` and expire after the claim's expiry plus skew. If Redis is unavailable, distribution claims are refused (fail closed); select it with `Modules:distribution-grpc:ClaimReplayStore=shared`, see [Distribution](../distribution/index.md#transport-and-security). |
| `AddLariRedisSkillActivationStore(connectionString)` | `ISkillActivationStore`, replacing any earlier registration. |
| `AddLariRedisLoginAttemptStore(connectionString)` | The concrete `RedisLoginAttemptStore` (entries with a one hour TTL) and nothing for the port: which counter answers for `ILoginAttemptStore` is the host's explicit choice, see below. A lockout counter is ephemeral by design. |

**Failed-login counter.** With `ConnectionStrings:Redis` the reference host composes `RedisFirstLoginAttemptStore` (`Lari.AI.Distribution.Redis.Identity`) for every provider: reads and writes go to Redis (the hot path of a brute-force attack does not reach the database), and when Redis raises an error or times out the call goes to the durable counter of the provider (MongoDB `login_attempts`, PostgreSQL `lari_login_attempts`, or the in-memory one) and `lari.login_attempts.fallback` is counted. Counts written to the durable store while Redis was down are not copied back, so at worst a lockout window starts over. Without Redis the counter of the provider is the counter. The choice is made once by `LoginAttemptStoreSelection` after the provider registered (it moves the provider's registration to a keyed slot and registers the Redis-first store as the one `ILoginAttemptStore`), so the order of registrations cannot decide which counter wins. `HostPersistence` reports the area as durable also when Redis holds the counter.

Redis has no adapter for users, tenants, settings, secrets, budgets, ledgers, catalogs, audit, module stores, CLI approvals or sessions: those are MongoDB or PostgreSQL (or the in-memory default). The earlier Redis persistence stores were deleted (breaking change, see the CHANGELOG); there is no importer.

Run fencing ([execution loop](../runtime/execution-loop.md#run-fencing)) uses these keys and fields. `RedisDistributedLockService` draws the fencing token inside the Lua script that creates the lease (`lari:lock:{resourceKey}`): `INCR` of `lari:lock:epoch:{resourceKey}`, or, when that counter is missing (it expired, or Redis restarted without persistence), a seed from the Redis clock in microseconds (`TIME`), so a counter that lapsed always restarts above every earlier token and a later acquisition cannot draw a token lower than one a store already holds. The counter carries a TTL (`FenceRetention`, 24 hours), so the keys of runs that are long finished disappear. `RedisRunEventBus` keeps the highest accepted token of a run in `lari:run:fence:{runId}` (`FenceRetention`, renewed by every accepted write) and publishes with one Lua script (fence check when a token is given, the run stream, one feed partition, the stream expiry and the notification), so the check and the appends are atomic. The lease script touches two keys and the publication three, and none is hash-tagged, so Redis Cluster is not supported for leases and events (it would answer `CROSSSLOT`); single instance and Sentinel are unaffected. A counter lost by Redis is re-seeded from the Redis clock, above every earlier token (see [run fencing](../runtime/execution-loop.md#run-fencing)). MongoDB (`agent_runs`, `run_checkpoints`) and PostgreSQL (`lari_agent_runs`, `lari_run_checkpoints`) store a `FencingToken` field next to the run or checkpoint (a record without it reads as `0`; no migration): the run stores compare it inside the same locked or conditional write that changes the run, and the checkpoint stores in one `findOneAndUpdate` with an update pipeline (MongoDB) or one `INSERT ... ON CONFLICT DO UPDATE ... WHERE` (PostgreSQL). A write with a lower token is refused (`false`) and changes nothing. The event archive (`IAgentRunEventStore`) is fed by the events the bus accepted and is not fenced on its own. The shared contract tests for the fenced members (`RunCheckpointStoreContractTests`, `RunStoreContractTests`, `RunEventBusFencingContractTests`, `DistributedLockFencingContractTests`) run for the in-memory implementations on every build and for Redis, MongoDB and PostgreSQL only when `LARI_TEST_REDIS`, `LARI_TEST_MONGO` and `LARI_TEST_POSTGRES` are set.

### Several replicas

Which bus, orchestrator and event sequence allocator the reference host registers is configuration, not code. By default it registers the in-memory bus and the single-node orchestrator, which is right for one replica, whatever else is configured (Redis next to them only adds locks and cancellation flags). Three keys choose the replicated variants; each fails the start naming the keys involved when what it needs is missing:

| Key | Values (default) | Needs |
| --- | --- | --- |
| `Lari:Runs:EventBus` | `memory`, `redis` (`memory`; `redis` with `Lari:Deployment:MultiReplica=true`) | `ConnectionStrings:Redis` |
| `Lari:Runs:Orchestration` | `single-node`, `distributed` (`single-node`; `distributed` with `MultiReplica`) | `ConnectionStrings:Redis` (the run lease) and a durable provider, MongoDB or PostgreSQL: the fencing token lives in the run store (`PostgresRunStore` compares and writes it under `SELECT ... FOR UPDATE`, `MongoRunStore` with a conditional update) |
| `Lari:Runs:SequenceAllocator` | `auto`, `local`, `redis` (`auto`: `redis` with the Redis bus, else `local`) | `ConnectionStrings:Redis` for `redis` |

`auto` is accepted for every key and means the default of the deployment mode. The distributed orchestrator replaces the single-node one (they are exclusive registrations) and starts the abandoned-run recovery worker; the Redis bus also becomes the feed the durable event history is written from, read by one lease holder per partition across the replicas.

**The replicated mode.** `Lari:Deployment:MultiReplica=true` (the Helm chart sets it when `replicaCount` is above one or autoscaling is on, `api.config.deployment.mode`) declares that the host runs next to other replicas. The host then refuses to start unless every prerequisite holds, and says so in one message that lists all that are unmet: a MongoDB or PostgreSQL provider (not `memory`), `ConnectionStrings:Redis`, the Redis bus, the distributed orchestrator, the Redis sequence allocator, `Lari:Billing:Holds:Mode` not `local`, `Lari:Chat:QuotaStore` not `local` and an explicit `Agent:WorkspaceDirectory` (a path on a volume every replica mounts: the Helm chart mounts a `ReadWriteMany` claim there, see [Replicated install](../operations/replicated-install.md)). The check runs while the host is composed, before any store is opened or written. `Lari:Chat:QuotaStore` (`auto`, `local`, `durable`) selects where the counters of the saved-message caps live: `auto` is the atomic quota store of the provider (`chat_input_usage` on MongoDB, `lari_chat_input_usage` on PostgreSQL), and a host without a durable provider counts in the process; `durable` stops the host when the provider has no such store. Rolling back to one replica means setting `Lari:Runs:EventBus=memory` and `Lari:Runs:Orchestration=single-node` together with `MultiReplica=false`; the validator refuses the in-memory variants with several replicas.

**Tool decisions are run events.** A person's approval or rejection of a tool call is published as the run event `ApprovalDecided` by the replica that took the decision (the hub, the REST approval routes and the CLI approval route all do), numbered by the same allocator as the run's other events. It reaches the subscribers on every replica and is replayed from the history. There is no SignalR backplane: the hub sends nothing from outside the subscribing call, and the browser client connects with WebSockets only and no negotiate request (`skipNegotiation`), so no session affinity is needed; the ingress in front of the API must allow WebSocket upgrades.

**Rate limits across replicas.** `Lari:RateLimiting:Store` is `process` (default: each pod keeps its own windows, so a limit of 30 a minute admits up to 30 times the replicas) or `redis` (the windows live in Redis, `lari:rl:{policy}:{partition}`: a sorted set of the window segments, one Lua call per limited request on the Redis clock, expiring two windows after the last use). The store is optional even in the replicated mode, because every limited request then costs a Redis round trip (`RedisRateLimiterBenchmarks` measures it). When Redis does not answer within the timeout (`Lari:RateLimiting:Redis:TimeoutMilliseconds`, 50), or answers with an error, the pod judges that request with a process-local limiter of the same size (the effective limit is then per pod) and counts `lari.ratelimit.fallback`. After `Lari:RateLimiting:Redis:FailuresBeforeOpen` (3) failures in a row the circuit opens, logs a warning, and every limiter of the host (they share one circuit) leaves Redis alone for `Lari:RateLimiting:Redis:CooldownSeconds` (2), so an outage costs the timeout once per cooldown and not on every request, while one slow answer does not move every policy to the per-replica count; a success resets the count. `GetStatistics` of a limiter adds the leases Redis answered to the local ones; a Redis that is down when the host starts is the same case (the connection is created on the first limited request, inside that handling), not a start failure of the limiter. `redis` without `ConnectionStrings:Redis` stops the start naming both keys.

### The Redis event bus: bounds, notification and the feed

The bus shares the lock Redis (with more memory, `redis.eventBus.maxmemory` in the Helm chart) and every source of growth is bounded; the options are bound from `Lari:Redis:EventBus` and validated when the host registers them (one error lists every invalid value):

| Key | Default | Range | Meaning |
| --- | --- | --- | --- |
| `RunStreamMaxLength` | 2000 | 100 to 50,000 | approximate `MAXLEN` of a run's live-tail stream (history comes from the durable event store) |
| `AllRunsStreamMaxLength` | 20,000 | 1,000 to 1,000,000 | entries one feed partition keeps while they are acknowledged |
| `FeedHardMaxLength` | 200,000 | at least 10 times the soft cap | beyond it entries are trimmed even when not acknowledged; a publish that finds a partition at the cap counts `lari.redis.feed.trimmed_unacked` |
| `FeedEnabled` | `true` | `true` or `false` | whether events are also written to the feed; see below |
| `FeedPartitions` | 4 | 1 to 64 | feed streams `lari:run:events:feed:{p}`; a stable hash of the run id picks one, so a run's events stay in order |
| `TerminalRetention` | 1 minute | 10 seconds to 7 days | a run stream expires this long after its terminal event |
| `ActiveRetention` | 2 hours | 5 minutes to 24 hours | a run stream expires this long after its last event (renewed by every publish), so the stream of a run that died goes too |
| `FenceRetention` | 24 hours | 1 hour to 30 days | TTL of the fence key, the lock epoch key and the sequence counter |
| `HighWatermarkPercent` | 85 | 50 to 99 | above this memory use the bus stops writing delta events to the live tail (`lari.redis.bus.shed`) |
| `MemoryPollInterval` | 15 seconds | 5 seconds to 5 minutes | how often `INFO memory` is read |
| `FeedGroup` | `lari-observers` | letters, digits, `-` | consumer group of the global feed |
| `FeedClaimIdle` | 1 minute | 10 seconds to 1 hour | idle time after which another consumer takes a pending feed entry |

A reader no longer polls on a timer: the publish script sends `PUBLISH lari:run:notify:{runId}` (and `lari:run:notify:feed:{p}`), the subscriber wakes on it, and a one-second fallback poll recovers a lost notification. Above the watermark only the live tail loses its deltas: the feed, and so the durable history (which is written only from the feed), stays complete. When the live tail was cut (the capped stream trimmed entries a reader had not passed) or dropped events (shed deltas), the publish script records it in a short-lived marker (`lari:run:dropped:{runId}`) and a subscriber of the run receives one event of type `HistoryReloadRequired` whose `sequence` is the highest sequence that may be missing; the hub then reloads the events after the last one it sent from the durable event store, so the client never has to infer a hole from sequence numbers. An out-of-memory error on a publish is counted (`lari.redis.bus.write_failures`) and does not fail the run; locks fail closed.

The feed is read through `IRunEventFeed` (`ConsumePartitionAsync`): `LariEventStreamingObserver` starts one `FeedPartitionSupervisor` per partition on every replica, and a partition has one active reader at a time, the holder of the lease `run-event-feed:{p}` (renewed every third of its lifetime; a replica that loses it stops reading and another continues from the group's last acknowledged entry, claiming with `XAUTOCLAIM` what a dead reader had read but not acknowledged). A delivery is acknowledged after the router handled it, so a failed one comes back after `FeedClaimIdle`; the durable history appends by event id, so a redelivery is harmless. Acknowledged entries are trimmed once a partition is longer than `AllRunsStreamMaxLength`, never past the first pending entry. The designated-forwarder topology (`Lari:Streaming:ObserverEnabled=false` elsewhere) still works but is no longer required with the Redis bus. `InMemoryRunEventBus` is a one-partition feed that only its own process reads, so it is read without a lease and keeps working when Redis is down (`IRunEventFeed.IsShared` is false); only a shared feed needs the lease, and when the lease cannot be taken the replica does not read that partition. The lease name is `run-event-feed:{p}` (it does not include the consumer group). The reference host does not use the Redis bus yet (host wiring is a later package).

**Each event is stored twice.** It goes to the run's live-tail stream and to one feed partition. The run stream is capped, expires and may skip deltas under memory pressure, so the feed, which the observer group acknowledges and trims only after acknowledgement, keeps its own copy. Where the observer reads the feed, an acknowledged partition is trimmed back to about `AllRunsStreamMaxLength`. Where nothing reads it (a host without event streaming), entries stay until `FeedHardMaxLength`; such a deployment can set `FeedEnabled` to `false`. The event streaming observer and the all-runs subscription then fail when they start. Use the same value in every process that shares the Redis instance: a process that reads the feed does not see that another one stopped writing it.

**Sizing.** An event takes about 700 bytes in a stream (an estimate, not measured). Worst case: `700 * ((ActiveRuns + RunsFinishedPerSecond * TerminalRetentionSeconds) * RunStreamMaxLength + AllRunsStreamMaxLength * FeedPartitions)`, plus about 200 bytes per run for the fence and epoch keys; with the defaults, 100 active runs and one run finished per second, about 283 MB. The bundled Redis of a replicated release gets 512mb (container limit `768Mi`); `noeviction` stays. The probe, the `redis-memory` health check and the alert rules are in [Redis memory and event bus alerts](../operations/redis-alerts.md).

**Event sequences.** Events of a run are numbered by `RunSequencer`: from the process-wide counter of the run (`RunSequenceLedger`, completing synchronously) or, for an agent that has a background tool (or skills, which can grant one) when a shared `IRunEventSequenceAllocator` is registered, from that allocator (`RedisRunEventSequenceAllocator`, `lari:run:seq:{runId}`, one Lua call that raises the counter to the caller's floor, increments it and refreshes the TTL). The notifier of background actions draws from the same allocator. The seed of a run that starts or resumes is the larger of the bus and the durable history (`IAgentRunEventStore.GetLastSequenceAsync`, an indexed query in MongoDB and PostgreSQL): the bus forgets a quiet run, and a resume seeded from the bus alone would renumber from 1 over the stored history.

Redis keeps some state only for a bounded time: a run-cancellation flag lives for 10 minutes (`RedisRunCancellationStore`) and a skill activation for 10 minutes (`RedisSkillActivationStore`). Every `AddLariRedis*` method connects with `ConnectionMultiplexer.Connect` when the shared multiplexer is first resolved, so the first registration to run decides the connection for the whole container (`TryAddSingleton`).

The event bus and distributed lock get separate module descriptors because the host can enable or disable those capabilities
independently. Register only the adapters the host intends to use and review their module descriptors in [Modules](../modules/index.md).

### Access cache (Redis)

The effective access of a user (roles, access profile ids and permissions, resolved from the account, the membership and the profiles) is cached so that the bearer handler does not read three stores on every request. It is a cache of a derived value, never a store: the database stays the only source of truth and every doubt is answered by reading it.

| Key | Default | Meaning |
| --- | --- | --- |
| `Lari:Access:Cache:Mode` | `auto` | `auto` is `redis` when `ConnectionStrings:Redis` is set and `process` otherwise; `process` is the in-process cache alone (correct on one instance, see below); `redis` fails the start, naming both keys, when there is no Redis connection string; `off` registers nothing and every request reads the stores. |
| `Lari:Access:Cache:L2TtlSeconds` | `30` (5 to 300) | Lifetime of an entry in Redis. |
| `Lari:Access:Cache:L1TtlSeconds` | `5` (0 to 30) | Lifetime of an entry in the process. `0` turns the in-process layer off. |
| `Lari:Access:Cache:L1MaxEntries` | `10000` (100 to 200000) | Bound of the in-process layer. |
| `Lari:Access:Cache:RedisTimeoutMilliseconds` | `150` (20 to 2000) | A Redis call slower than this counts as a failure. |
| `Lari:Access:Cache:CircuitOpenSeconds` | `10` (1 to 120) | After a Redis failure the cache is bypassed for this long and the stores answer. |
| `Lari:Access:Cache:Strict` | `false` | `true` removes the in-process layer and makes a write fail with `503 access_cache_unavailable` when its invalidation cannot reach Redis (see below). |

The Redis adapter reuses the host's connection (`ConnectionStrings:Redis`); nothing new is opened except one subscription to the invalidation channel. The environment form of a key is `Lari__Access__Cache__Mode` and so on. The Compose file maps every key with the host default (`LARI_ACCESS_CACHE_MODE`, `LARI_ACCESS_CACHE_L2_TTL_SECONDS`, `LARI_ACCESS_CACHE_L1_TTL_SECONDS`, `LARI_ACCESS_CACHE_L1_MAX_ENTRIES`, `LARI_ACCESS_CACHE_REDIS_TIMEOUT_MS`, `LARI_ACCESS_CACHE_CIRCUIT_OPEN_SECONDS`, `LARI_ACCESS_CACHE_STRICT`) and the chart does it under `api.config.accessCache.*` (`mode`, `l2TtlSeconds`, `l1TtlSeconds`, `l1MaxEntries`, `redisTimeoutMilliseconds`, `circuitOpenSeconds`, `strict`; a key is rendered only when it differs from the default, and the render checks the ranges above and that `mode: redis` has a Redis). The integrity key is `LARI_ENCRYPTION_KEY`, which the Compose file and the chart's API Secret already provide (nothing to add; with `api.secrets.existingSecret` your Secret must hold it, and every replica must read the same one).

**How it stays correct.**

- One counter per tenant, the epoch (`lari:acp:{tenant}:epoch`), is the authority. Every cached value (`lari:acp:{tenant}:acc:{userId}`) carries the epoch it was read under; a value under another epoch is stale and is ignored. One invalidation therefore removes every entry of the tenant at once, without scanning keys. A missing counter (a Redis restart or flush) is seeded from the Redis clock, so it never goes back.
- A profile, membership, account (active, e-mail, user name, display name) or default-profile change bumps the epoch before and after the write, and announces the new epoch on the channel `lari:acp:inval`, so the other replicas drop their in-process entries. Sign-ins and other account writes do not invalidate.
- A fill never overwrites a newer epoch: the epoch and a local generation are captured before the stores are read, and the value is written to Redis by an epoch-checked script and to the process only if no invalidation happened meanwhile. Concurrent lookups of one user share one read of the stores, keyed by that same epoch.
- The cached value is serialized with an HMAC-SHA256 tag whose key is derived (HKDF) from `LARI_ENCRYPTION_KEY`, over the tenant, the user, the epoch and the payload. A value that fails the check, or belongs to another tenant or user, is a miss and counted in `lari.access.cache.tamper`: someone with write access to Redis cannot grant access by planting a value.
- **Redis down never opens access.** A failed or slow call opens a circuit for `CircuitOpenSeconds`; while it is open every lookup is answered by the stores and counted as a fallback. An invalidation that could not reach Redis is retried (three attempts), logged with the tenant, counted in `lari.access.cache.invalidation_failures` and remembered, then flushed with the first lookup after the circuit closes.

**What is and is not guaranteed.** The replica that handled the change sees it on its next request. Another replica sees it on its next request too, except in two failure cases that the default accepts and `Strict` removes: when the pub/sub message is lost the other replica may serve its in-process entry for up to `L1TtlSeconds` (5 s by default); and when the epoch bump itself failed (a double fault: Redis down while a profile was revoked), Redis entries can survive up to `L2TtlSeconds` (30 s) until the remembered bump is flushed. In `Strict` mode the in-process layer is off, and a write whose first bump fails answers `503 access_cache_unavailable` instead of leaving that window open; the second bump never fails the request. The hub (`/hubs/lari/runs`) closes the connections of a user who lost access when the invalidation reaches the replica, and each invocation re-resolves access anyway.

**Without Redis.** `auto` selects the in-process cache (the same as `Mode=process`): one lookup per user is kept for `L1TtlSeconds` and every change made on this instance invalidates it at once, so a single instance is exactly as right as with the stores alone. Nothing tells another instance, so with several instances and no Redis a revoked access can live on the **other** instances for at most `L1TtlSeconds` (5 s by default, 30 s at the most). The host logs a warning at start when it runs this way, and `host.accessCache.note` states the delay. Configure Redis for several instances, set `Strict=true` (no in-process entries, so nothing is cached without Redis) or `Mode=off` when even that window is not acceptable.

`GET /api/admin/system/status` reports the state as `host.accessCache` (`mode`, `circuit`, `feed`, `l1Entries`, `strict`, and a `note` in process mode). Metrics are in [Access cache metrics](../observability/index.md#access-cache-metrics) and the alert rules in [Redis alerts](../operations/redis-alerts.md#access-cache-rules). The Docker-backed tests are `RedisAccessCacheTests` in `Lari.AI.Persistence.Integration.Tests`.

## Vector and graph storage

Parameters, defaults, named instances and limits of the Qdrant, in-memory and
Neo4j packages are in [Vector and graph storage](vector-and-graph-storage.md).
Qdrant can use `ConnectionStrings:Qdrant` (a host name, `host:port` or an `http`/`https` URI) or explicit gRPC endpoint settings:

```csharp
services.AddLariQdrantVectorStore(configuration);
// or: services.AddLariQdrantVectorStore(host: "localhost", port: 6334);
```

The default endpoint is `localhost:6334` (gRPC). `name:` registers an additional
named Qdrant module, and `apiKey:` implies TLS. The in-memory store is
registered with `services.AddLariInMemoryVectorStore()` (module `in-memory-vector`).
The package rejects an API key over plain HTTP unless insecure use is
explicitly allowed. A named registration adds another Qdrant module and
factory; tenant/capability routing is described below.

Metadata filters are typed like the stored payload: a string, integer or boolean condition matches a field of the same
type only (a filter on `"2"` does not match the integer `2`), in Qdrant and in the in-memory store alike. A search on a
collection that does not exist returns no results, and the record id a search returns is the id that was upserted, even
when it is not a GUID (Qdrant keeps the original in the reserved payload key `__lari_id`, which search results hide).
`MinScore` is inclusive.

Neo4j provides the graph and memory tier:

```csharp
services.AddLariNeo4jMemory(
    uri: "bolt://localhost:7687",
    user: "neo4j",
    password: "...");
```

The default registration is `neo4j`; named registrations can target
independent clusters. The driver connects lazily, so registration alone does
not prove that the service is reachable.

The RAG document graph stores `:Document` and `:Chunk` nodes with `tenantId` and `collectionId` properties (`collectionId` is the RAG collection
id as text). `:Entity` nodes are shared per tenant and carry no collection. Nodes written before `collectionId` existed have none until the
document is indexed again.

`IVectorStore.CreateCollectionAsync` is idempotent only for identical parameters: creating a collection that already exists with a different
dimension or distance throws `InvalidOperationException` in both the Qdrant and the in-memory store, and the in-memory store also rejects
upserts and searches with a vector of the wrong length. A host that changed `memoryEmbeddingDimensions` on existing data now gets an error on
save and search instead of silently wrong scores.

## Tenant and capability bindings

The Qdrant vector-store and Neo4j graph-store resolvers can select a different
registered module for each tenant and capability. Resolution checks, in
order: an explicit `ICapabilityBackendBindingStore` record, the legacy
capability-specific then category-wide module-config value, and finally the
first enabled module in that category, a persistent one before a process-local
one (`in-memory-vector`, marked `ModuleDescriptor.IsProcessLocal`). Explicit/configured
names are checked against the registered category and tenant enablement before use.
The canonical `qdrant` module with `Host` and `Port` left at their defaults and no
API key of its own connects to the server the host wired.

The vector-store, graph-store and embedding-generator resolvers keep what they
built for a tenant and module for a short time-to-live (30 seconds by default;
`ModuleResolutionCacheOptions.Ttl`, `TimeSpan.Zero` reads the module
configuration on every call). The module enablement and configuration stores themselves sit behind a separate 5-second read cache (`AddLariModuleStoreCaching`; see [store read patterns](../operations/performance-and-log-levels.md)), so the two TTLs add up in the worst case. Within the TTL a call reads no module
configuration; after it the configuration is read again, so a module or
parameter change takes effect within the TTL without a restart. An unchanged
configuration keeps the existing client.

Hosts can expose the admin routes by registering
`ICapabilityBackendBindingStore` and the generic Web API; see the
[backend-binding API and host requirements](../web/host-api.md). MongoDB
registers a durable store; Runtime also supplies an in-memory fallback for
local scenarios. A host that needs restart-safe bindings should use a durable
store.

Many Core contracts also have in-memory implementations for local hosts and
tests. Adding a persistence package does not provision its service or
credentials; provide those through host configuration or a secret store.

## Integration tests

`Lari.AI.Persistence.Integration.Tests` in this repository covers the MongoDB,
PostgreSQL, Neo4j and Qdrant adapters and the Redis coordination code. Its fixture supports managed
Testcontainers and explicitly configured external services. Read the
[Persistence Integration Tests guide](../../Lari/Lari.AI.Persistence.Integration.Tests/README.md)
for the `LARI_TEST_INFRA_MODE` choices, endpoint variables (explicit, with no
local defaults), cleanup boundaries and commands. The storage-provider emulator suite is maintained separately;
see [Storage](../storage/index.md).

Redis verification: the Redis integration classes (lock, event bus, fencing, step idempotency and claim replay) need Docker and run against a real Redis container (see [Docker-backed integration tests](../operations/integration-tests.md)). Redis Cluster, replicas or Sentinel failover, AOF/RDB persistence modes and TLS or managed Redis are not covered.

Port contract suites live in `Lari.AI.ContractTests` (abstract classes, one per port); each adapter runs the same suite, in
memory inside that project and against real services from this one.

| Suite | Port | Runs on |
| --- | --- | --- |
| `ChatStoreContractTests` | `IChatSessionStore`, `IChatMessageStore` | In memory, MongoDB (`MongoChatStoreContractTests`), PostgreSQL (`PostgresChatStoreContractTests`) |
| `MemoryBackendContractTests` | `IMemoryBackend` | In memory (full-text and vector tiers), MongoDB, PostgreSQL, Neo4j (`*MemoryBackendContractTests`) |
| `VectorStoreContractTests` | `IVectorStore` | In memory, Qdrant (`QdrantVectorStoreContractTests`) |
| `GraphDocumentStoreContractTests` | `IGraphDocumentStore` | In memory, Neo4j (`Neo4jGraphDocumentStoreContractTests`) |
| `KeywordRetrievalBackendContractTests` | `IKeywordRetrievalBackend` | In memory, Neo4j (`Neo4jKeywordRetrievalBackendContractTests`) |
| `RunCheckpointStoreContractTests`, `RunStoreContractTests` (fencing cases) | `IRunCheckpointStore`, `IRunStore` | In memory, MongoDB (`MongoRunCheckpointStoreContractTests`, `MongoRunStoreContractTests`), PostgreSQL (`PostgresRunCheckpointStoreContractTests`, `PostgresRunStoreContractTests`); plus offline checks of the MongoDB documents (`MongoRunFencingMappingTests`) |
| `RunEventBusFencingContractTests` | `IRunEventBus` (`TryPublishAsync`, `TryFenceAsync`) | In memory, Redis (`RedisRunEventBusFencingContractTests`); plus offline checks of the Redis scripts and arguments (`RedisFencingScriptTests`) |
| `DistributedLockFencingContractTests` | `IDistributedLockHandle.FencingToken` | In-memory lock of the common sample project (`Lari.Samples.Common.Tests`), Redis (`RedisDistributedLockFencingContractTests`) |
| `ClaimReplayStoreContractTests` | `IClaimReplayStore` | In memory, Redis (`RedisClaimReplayStoreContractTests`, plus `RedisClaimReplayStoreTests` for key and TTL shape and two connections) |
| `RagCatalogStoreContractTests` | `IRagCatalogStore` | In memory, MongoDB and PostgreSQL (`*RagCatalogStoreContractTests`, including the ingestion-claim, renewal and status-listing cases with a concurrent claim; `MongoRagIngestionWorkerTests` runs two ingestion recovery workers over the MongoDB catalog and expects one winner per document) |
| `LargeInputQuotaStoreContractTests` | `ILargeInputQuotaStore` | In process (`InMemoryLargeInputQuotaStoreContractTests`, run), MongoDB (`MongoLargeInputQuotaStoreContractTests`) and PostgreSQL (`PostgresLargeInputQuotaStoreContractTests`), both run against real databases; the suite includes 64 parallel reservations against a cap that admits 10 and two store instances over one database |
| `RagCleanupStoreContractTests` | `IRagCleanupStore` | In memory, MongoDB and PostgreSQL (`*RagCleanupStoreContractTests`, which also check that a task survives a new store instance) |
| `MemoryPolicyStoreContractTests`, `MemoryAuditStoreContractTests` | `IMemoryPolicyStore`, `IMemoryAuditStore` | In memory, MongoDB (`MongoMemory*StoreContractTests`), PostgreSQL (`PostgresMemoryPolicyStoreContractTests`, `PostgresMemoryAuditStoreContractTests`) |
| `IntegrationCatalogStoreContractTests` | `IIntegrationCatalogStore` | In memory, MongoDB (`MongoIntegrationCatalogStoreContractTests`, which also checks the index migration), PostgreSQL (`PostgresIntegrationCatalogStoreContractTests`); includes the per-tenant uniqueness of an exposed tool name |
| `LoginAttemptStoreContractTests` | `ILoginAttemptStore` | In memory, MongoDB (`MongoLoginAttemptStoreContractTests`; `MongoLoginAttemptStoreTests` keeps the restart and index cases), PostgreSQL (`PostgresLoginAttemptStoreContractTests`); the suite passes a manual clock and the entry lifetime to the factory |
| `MemoryPolicyTemplateStoreContractTests` | `IMemoryPolicyTemplateStore` | In memory, MongoDB (`MongoMemoryPolicyTemplateStoreContractTests`), PostgreSQL (`PostgresMemoryPolicyTemplateStoreContractTests`) |
| `MemoryRankingPolicyStoreContractTests` | `IMemoryRankingPolicyStore` | In memory, MongoDB (`MongoMemoryRankingPolicyStoreContractTests`), PostgreSQL (`PostgresMemoryRankingPolicyStoreContractTests`) |
| `RagPolicyStoreContractTests` | `IRagPolicyStore` | In memory, MongoDB (`MongoRagPolicyStoreContractTests`), PostgreSQL (`PostgresRagPolicyStoreContractTests`) |
| `StoragePreferenceStoreContractTests` | `IStoragePreferenceStore` | In memory (the Storage package fallback; test-only reference), MongoDB (`MongoStoragePreferenceStoreContractTests`), PostgreSQL (`PostgresStoragePreferenceStoreContractTests`) |

`MongoMemoryPolicyStoresRestartTests` checks that templates and ranking policies (including `TierWeights`) survive a new store instance on the same database, that the same policy id stays isolated across tenants, and that the migration is idempotent; `MongoMemoryPolicyStoresRegistrationTests` checks the DI precedence over the in-memory defaults. `PostgresPolicyStoresRestartTests` is the PostgreSQL counterpart (a second store instance on the same data source, cross-tenant isolation for the same policy id), and `PostgresPolicyStoresRegistrationTests` checks the DI precedence of `AddLariPostgresMemoryPolicyStores()` and `AddLariPostgresRagPolicyStore()` plus the JSON round-trip of the stored records. The PostgreSQL policy, catalog, governance and login-counter tests share one xUnit collection (`PostgresStoreTables`) and drop their tables (`lari_memory_policy_templates`, `lari_memory_ranking_policies`, `lari_rag_policies` and the tables of the stores above) when they finish, so use a disposable PostgreSQL. `StoragePreferenceRestartTests` (and `PostgresStoragePreferenceRestartTests`) check that a storage preference survives a new store instance, that a deleted one stays deleted, that tenants stay isolated, and that `StorageUsageResolver` resolves the persisted preference after a restart and still throws `ModuleNotEnabledException` for a disabled provider; the registration tests check the DI precedence over `AddLariStorage()` and that a host store registered first wins. The persistence packages do not reference `Lari.AI.Storage`; only the test projects do.
