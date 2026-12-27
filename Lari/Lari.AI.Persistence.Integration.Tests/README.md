# Persistence, graph and vector integration tests

This project runs service-backed contracts for the community MongoDB, Redis, PostgreSQL, Neo4j and Qdrant adapters, and one journey of the reference API host (`CoreApiMongoRestartJourneyTests`, `Persistence/MongoDB`) that starts `Lari.AI.Api` against a real MongoDB, configures it over HTTP, starts a second host instance on the same database and checks that the state is still there; it is skipped when no MongoDB is available, like the other MongoDB tests. MongoDB, Redis, PostgreSQL and cross-store cases live under `Persistence/`; graph/vector adapter cases live under `GraphAndVectorStorage/`. Every test that touches a service obtains its connection through `IntegrationInfrastructure`.

## Infrastructure modes

Set `LARI_TEST_INFRA_MODE` to choose how endpoints are selected:

- `auto` (default) reuses an external service only when its `LARI_TEST_*` endpoint variable is explicitly set and reachable. It starts an owned Testcontainer for each remaining service. When Docker is not available, the service stays unconfigured and the tests that need it are skipped, while the other tests run. Any other container startup failure, or an explicitly configured endpoint that cannot be reached, still fails. This avoids silently connecting to a service on localhost that might contain another project's data.
- `testcontainers` ignores endpoint variables and requires fresh MongoDB, Redis, PostgreSQL, Neo4j and Qdrant containers. A startup or mid-run connection failure fails the test run rather than becoming a skip. The CI workflow uses this mode.
- `external` starts no containers. It uses only the endpoints whose variables you set; services with no variable, or that are unreachable, produce skips. Use a disposable, isolated instance because these tests create and delete service data.

There is no built-in endpoint for any service: a connection is attempted only when its variable is set explicitly. When neither the variable nor a container provides a service, the tests that need it are skipped with a reason that names the variable, and nothing connects to `127.0.0.1` or any other address. A guard test in `Lari.AI.Architecture.Tests` fails if a test source adds a loopback host with a well-known infrastructure port.

The fixture owns only containers it starts. It removes those containers in reverse startup order, even if removing one of them fails. It never manages the Kubernetes cluster or containers created by other projects. External service endpoints are never cleaned up by the fixture.

| Service | Endpoint variables (no defaults; all required for that service) | Container image in managed modes |
|---|---|---|
| MongoDB | `LARI_TEST_MONGO` (a MongoDB connection string) | `mongo:8.0.32` |
| Redis | `LARI_TEST_REDIS` (a StackExchange.Redis configuration string) | `redis:8.10.1` |
| PostgreSQL | `LARI_TEST_POSTGRES` (an Npgsql connection string) | `postgres:17.11-alpine3.23` |
| Neo4j Bolt | `LARI_TEST_NEO4J` (a Bolt URI) and `LARI_TEST_NEO4J_PASSWORD` (user `neo4j`) | `neo4j:5.10` |
| Qdrant gRPC | `LARI_TEST_QDRANT_HOST` and `LARI_TEST_QDRANT_PORT` | `qdrant/qdrant:v1.18.1` |

The MongoDB tests create uniquely named databases. The Redis tests generally use Lari-prefixed keys and remove the keys they own; some keyspace indexes are shared names, so do not point them at an application Redis. PostgreSQL integration contracts use fixed `lari_module_enablement` and `lari_module_config` tables and explicitly drop those tables during cleanup, so PostgreSQL must be disposable or isolated. The classes run in parallel and the concurrency tests open many connections at once, so start an external server with `max_connections=500` (the managed container already does); with the default of 100 some of them fail with `53300: sorry, too many clients already`. Neo4j tests scope cleanup to generated tenant IDs. Qdrant tests generate unique collection names and delete the collections they created. The managed mode provides process isolation for the entire suite.

Skip messages report host/port only (or `<not configured: set LARI_TEST_...>` when the variable is unset); they do not print credentials or full connection strings. In `testcontainers` mode, a skip caused by a service disappearing is converted into a test failure.

## Run

Run from the `l4ri` repository root in the same OS/runtime environment that exposes Docker:

```bash
export LARI_TEST_INFRA_MODE=testcontainers
dotnet test --project Lari/Lari.AI.Persistence.Integration.Tests/Lari.AI.Persistence.Integration.Tests.csproj --configuration Release --verbosity normal
```

The aggregate community integration gate runs this project together with graph/vector and object-storage suites:

```bash
export LARI_TEST_INFRA_MODE=testcontainers
pwsh ./scripts/qa-integration.ps1 -Configuration Release
```

The aggregate gate must report zero failures and zero skips. Storage emulator tests live in the separate `Lari.AI.Storage.Integration.Tests` project.

## Distributed-run process recovery

`DistributedRunProcessingTests.RecoveryWorker_WhenOwnerProcessIsKilled_RecoversRunAndPublishesOneTerminalEvent` launches a separate .NET process that executes the production `DistributedAgentRunOrchestrator` against the test's MongoDB and Redis. The test moves the run to `Running`, starts the real `AbandonedRunRecoveryService` loop in the surviving test process, then kills the owner process without allowing lease disposal. It verifies that the lease key remains after process exit, shortens only that orphaned key's TTL to keep the test bounded, and waits for MongoDB to record `Failed` plus exactly one `RunFailed` event.

The process host is a test-only executable copied beside this project's test output; it is not packable and is not referenced by framework runtime projects. Run the full integration project in `testcontainers` mode so MongoDB and Redis are disposable. The recovery case uses a unique MongoDB database and run ID and removes its per-run Redis lock and event stream in cleanup.
