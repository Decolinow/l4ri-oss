← [Persistence adapters](index.md) · [Documentation home](../README.md)

# Persistence providers of the community host

The community API host (`Lari.AI.Api`) keeps its own state (users, module configuration, provider keys, secrets, agents, chat sessions, run history, budgets, audit) in one store that you choose. The default of the public install is **MongoDB**, pre-configured, so a plain `docker compose` or Helm install works without a decision; any of the others is one setting away.

## Choosing

`Lari:Persistence:Provider` (environment `Lari__Persistence__Provider`) takes `mongodb`, `postgresql` or `memory`. Redis is not a provider (it is locks and cache, see below): the value `redis` is rejected like any other unknown value. The host checks it at start and stops with a message that names the allowed values, or the connection string the provider needs and does not find:

| Provider | Connection string | Other keys |
| --- | --- | --- |
| `mongodb` | `ConnectionStrings:Mongo` | `Lari:Persistence:Mongo:Database` (default `lari`), `Lari:Persistence:Mongo:Required`, `Lari:Persistence:Mongo:TlsCaFile` (PEM file of the private CA that signed the server certificate; the .NET driver does not read `tlsCAFile` from the connection string) |
| `postgresql` | `ConnectionStrings:Postgres` (Npgsql format) | none; tables are created on first use |
| `memory` | none (every connection string is ignored) | none |

`ConnectionStrings:Redis` is read next to any provider; `Lari:Persistence:Redis:Required` (default `false`) makes the host fail at start when it is missing.

When the provider is unset the host infers it: a MongoDB string wins, then a PostgreSQL string, then memory. A Redis string alone resolves to memory with Redis locks, and the host logs one warning. The explicit provider is the preferred way. Connection strings are never echoed in an error or a log, and a malformed one is reported by key only.

| Install | How to choose |
| --- | --- |
| Docker Compose | the default is MongoDB, hardened: the API connects as the application user `lari_app` (readWrite and dbAdmin on its database only, created by the one-shot `mongo-init`) over TLS (`--tlsMode requireTLS`, a locally generated CA); `scripts/local-stack.sh backup` and `restore` use `lari_backup` ([runbook](../operations/mongodb-backup-restore.md)); add `-f compose.postgres.yaml` or `-f compose.no-persistence.yaml` (both in `Lari/Lari.AI.Api`), or `scripts/local-stack.sh --persistence mongodb\|postgresql\|memory` |
| Helm (`l4ri-app`) | the default is MongoDB and **the chart deploys it** (`mongodb.enabled`: StatefulSet, PVC, authentication, generated and retained passwords, an application user created by an init container, TLS with a chart-generated CA, NetworkPolicy, optional backup CronJob), so a plain `helm install` is persistent. Another provider: `api.config.persistence.provider` plus `api.secrets.postgresConnectionString`, or `memory`; an external MongoDB: `mongodb.enabled=false` plus `mongodb.external.uri` (or `api.secrets.mongoConnectionString`); each can come from `api.secrets.existingSecret`. A provider without its connection string fails the render, it never falls back to memory. Examples in `helm/l4ri-app/values-examples/` |
| Anything else | the environment variables above |

The Helm chart section of the [l4ri-app README](../../helm/l4ri-app/README.md#persistence-bundled-mongodb) lists the bundled MongoDB's settings (image `mongo:8.0.32`, `--auth`, TLS, user 999, read-only root, volume size and cache), the init containers that make the API wait for it and create the application user, and the optional backup CronJob.

**Switching never moves data.** The new store starts empty and the old one is left untouched: switching back finds the old data. `local-stack.sh` says so and refuses to switch an existing install without `--yes`.

## What each provider keeps

The Modules page and `GET /api/admin/modules/persistence` report this live: `coverage.durable` lists the areas the selected store holds and `coverage.inMemory` the areas whose store is an in-memory one. A port the provider does not cover falls back to memory for that port only. The table is what the host reports for each provider (checked in a running stack, and pinned by the host composition tests):

| Area | MongoDB | PostgreSQL | Memory |
| --- | --- | --- | --- |
| Users, tenants and settings | durable | durable | memory |
| Sign-in sessions | durable | durable | memory |
| Failed-login counters (lockouts) | durable | durable | memory |
| Module enablement and configuration (provider keys) | durable | durable | memory |
| Secrets | durable | durable | memory |
| Integration catalogs (API tools, MCP servers) | durable | durable | memory |
| Budgets, usage ledgers, embedding price overrides | durable | durable | memory |
| Security audit | durable | durable | memory |
| Agents | durable | durable | memory |
| Chat sessions and messages | durable | durable | memory |
| Runs, events, checkpoints | durable | durable | memory |
| Background tool actions | durable | durable | memory |
| Memory governance | durable | durable | memory |
| RAG catalog | durable | durable | memory |
| RAG cleanup tasks | durable | durable | memory |

The same holds for the user memories (full-text memory backend), prompt and skill catalogs, placeholders and CLI sessions: MongoDB and PostgreSQL keep them, memory does not. The failed-login counter is kept by MongoDB and PostgreSQL (lockouts survive a restart) and is lost with the memory provider; the Redis counter of `Lari.AI.Distribution.Redis` is not wired in the reference host. Not covered by any provider (always in memory): the run event bus and the single-node orchestrator (a run executing when the process stops is not resumed), the skill activation of a running agent, RAG import settings and the graph document store. Vector points are in Qdrant and graph data in Neo4j.

## Comparing them

| | MongoDB | PostgreSQL | Memory |
| --- | --- | --- | --- |
| Coverage | full | full | none |
| Survives a restart | yes | yes | no |
| Compose | default (`mongo:8.0.32`, volume `mongo-data`) | `compose.postgres.yaml` (`postgres:17.11-alpine3.23`, volume `postgres-data`) | `compose.no-persistence.yaml` |
| Setup | indexes created at start | tables created on first use | none |
| Readiness check | `mongodb` (`ping`, 3 s) | `postgresql` (`SELECT 1`, 3 s) | none |
| Use it for | the default; the broadest coverage | an installation that already runs PostgreSQL (the chart bundles none: bring the database and set `api.secrets.postgresConnectionString`) | tests, `dotnet run`, throwaway try-outs |

## Redis is locks and cache

With any provider, `ConnectionStrings:Redis` adds **locks and cache**, never persistence: nothing the host needs after a restart lives in Redis, and no provider stores state there. The Compose and Helm installs run a bundled Redis for it: ephemeral (no append-only file, no snapshots, no volume), password-protected, internal network only, `maxmemory` 64 MB with `noeviction`. The roles of Redis in the framework and what this host wires:

| Role | Where | Wired in the reference host |
| --- | --- | --- |
| Distributed lock with fencing (`lari:lock:*`, counters `lari:lock:epoch:*` with a 24 hour TTL, re-seeded from the Redis clock when missing) | `RedisDistributedLockService` (`Lari.AI.Distribution.Redis`) | registered; consumed by the distributed orchestrator and the abandoned-run recovery, which the host runs when `Lari:Runs:Orchestration` is `distributed` (the default with `Lari:Deployment:MultiReplica=true`; see [Several replicas](index.md#several-replicas)) |
| Run cancellation flags (`lari:run:cancel:*`, TTL 10 min) | `RedisRunCancellationStore` | registered and used by the cancel endpoint |
| Module descriptor, category Cache | `redis` | an ordinary enabled module "Redis (locks and cache)" |
| Run event bus (`redis-eventbus`) with the partitioned feed | `RedisRunEventBus` (capped and expiring streams, notification, consumer group; see [the bus](index.md#the-redis-event-bus-bounds-notification-and-the-feed)) | wired when `Lari:Runs:EventBus` is `redis` (the default with `Lari:Deployment:MultiReplica=true`); otherwise the host keeps the in-memory bus, which is right for one replica only |
| Failed-login counter | `RedisLoginAttemptStore` behind `RedisFirstLoginAttemptStore` | wired: with Redis it wins for every provider and falls back to the provider's durable counter (`lari.login_attempts.fallback`) |
| Event sequence allocator | `RedisRunEventSequenceAllocator` | wired when `Lari:Runs:SequenceAllocator` resolves to `redis` (`auto` with the Redis bus); the default is the in-process counter |
| Rate-limit windows (`lari:rl:{policy}:{partition}`, a sorted set of window segments, TTL of two windows) | `RedisSlidingWindowRateLimiter` | optional: wired with `Lari:RateLimiting:Store=redis`; the default `process` keeps the windows in each pod |
| Run step idempotency, claim replay, skill activation | Redis stores of `Lari.AI.Distribution.Redis` | not wired: MongoDB or PostgreSQL hold step idempotency; the others are in memory |

Because the fencing counters must not be evicted, an eviction policy that drops keys would break the monotonic fencing token. That is why the bundled Redis uses `noeviction`: a full Redis refuses writes and locks fail closed, which the memory alerts guard against ([Redis alerts](../operations/redis-alerts.md)). Restarting it empties it, which is safe: the leases it holds are short and a counter that is gone is re-seeded from the Redis clock, above every earlier token. Keep the Redis of a multi-replica installation outside the stack, with its own persistence and sizing.
