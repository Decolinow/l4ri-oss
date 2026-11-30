← [Operations](index.md)

# Docker-backed integration tests

The persistence, graph, vector and storage integration suites (and the reference API host's MongoDB restart journey) start disposable MongoDB, Redis, PostgreSQL, Neo4j, Qdrant, Kafka and storage-emulator containers through Testcontainers. They need a Docker engine that the test process can reach, on Linux, macOS or a Windows machine with a Linux Docker host. This page describes how to run them and what they cost. The environment variables and modes of the suites are in the [persistence test project README](../../Lari/Lari.AI.Persistence.Integration.Tests/README.md); the aggregate runner is `scripts/qa-integration.ps1`.

## Prerequisites

- A Docker Engine reachable from the shell that runs `dotnet test`. Run .NET in the same environment that exposes the Docker daemon.
- The .NET 10 SDK on the path.
- A clone of the repository on a local file system. Build there rather than on a network or cross-OS mount: builds are several times faster and file watching and permissions behave. A git worktree is usable only from the environment that created it.

## Run

From the repository root:

```sh
export LARI_TEST_INFRA_MODE=testcontainers
dotnet test --project Lari/Lari.AI.Persistence.Integration.Tests/Lari.AI.Persistence.Integration.Tests.csproj --verbosity normal
dotnet test --project Lari/Lari.AI.Integration.Tests/Lari.AI.Integration.Tests.csproj --verbosity normal
dotnet test --project Lari/Lari.AI.Storage.Integration.Tests/Lari.AI.Storage.Integration.Tests.csproj --verbosity normal
```

`LARI_TEST_INFRA_MODE=testcontainers` makes a container that cannot start a failure rather than a skip, so a green run means every service was really used. The Testcontainers resource reaper (`testcontainers/ryuk`) removes the containers and networks of a run even if the test process is killed. The suites publish container ports on random host ports, so they do not collide with a stack that already uses 3000, 8080, 6333, 6334, 6379, 7474 or 7687.

To run one class, add the xunit v3 filter after the project: `--filter-class "*BackgroundActionStoreContractTests"`.

Projects that run without Docker (`Lari.AI.Persistence.MongoDB.Tests`, `Lari.AI.Distribution.Redis.Tests`, `Lari.AI.VectorStorage.Qdrant.Tests`, `Lari.AI.ContractTests`) run the same way. Where `dotnet test` does not discover a test project, start its executable directly (`./Lari/<Project>/bin/Debug/net10.0/<Project>`).

## Images

`bash scripts/pull-test-images.sh` pulls what the suites need; `--list` prints the images without pulling them.

| Image | Used by |
|---|---|
| `mongo:8.0.32` | MongoDB stores |
| `redis:8.10.1` | Redis stores |
| `postgres:17.11-alpine3.23` | PostgreSQL stores |
| `neo4j:5.10` | graph store, graph explorer |
| `qdrant/qdrant:v1.18.1` | vector store |
| `adobe/s3mock:5.2.3`, `fsouza/fake-gcs-server:1.54.0`, `mcr.microsoft.com/azure-storage/azurite:3.37.0` | storage integration tests |
| `confluentinc/cp-kafka:7.5.12` | Kafka streaming tests |
| `testcontainers/ryuk:0.14.0` | resource reaper |

Together the images take about 5 GB. Pulling them is safe next to a running stack: the tags differ from a stack's, so nothing the stack uses is replaced.

## Cost

Plan for about 4 CPU cores and 8 GB of memory available to Docker, 5 GB of disk for the images, and roughly 1.5 GB for the NuGet cache and the build output. The whole persistence project runs in a few minutes and holds up to five service containers at a time.

After a run, `docker ps -a` and `docker volume ls` show only what was there before: the suites remove their containers and create no named volumes. Do not run `docker system prune` or `docker volume prune` on a machine that also hosts a stack; neither is needed to clean up after the suites.

## What the suites cover

- The MongoDB and PostgreSQL stores run the shared store contract suites (background actions, budget reservations, usage ledgers, memory governance, RAG catalog, MCP OAuth, login counters and more) against real databases, including restart journeys and parallel budget-hold cases.
- MongoDB stores keep timestamps as UTC instants; the tests write the same instant through several UTC offsets and check paging, windows and bounds (see [MongoDB timestamps](../persistence/index.md#mongodb-timestamps)).
- The Redis layer (bus, run fencing, lock epochs, event sequence allocation, budget hold front) runs its Lua scripts against a real Redis.
- The graph and vector suites run the Neo4j graph store and graph explorer (search, detail, neighbors) and the Qdrant store.
- The storage suites run the S3, Azure Blob and Google Cloud Storage adapters against s3mock, Azurite and fake-gcs-server, including the usage export provider cases.
- `CoreApiMongoRestartJourneyTests` runs the shipped API host against a real MongoDB and restarts it (a second host instance on the same database and key): users, authentication session, module settings, provider key, secret, agent, chat session and run history survive. Background actions, budgets, usage ledgers, memory and the RAG catalog are verified through their contract suites and the host composition test (`CoreApiMongoHostCompositionTests`, no Docker).

## Not covered

- Neo4j 2026.x: the suites pin `neo4j:5.10`; a stack that runs a newer Neo4j needs its own check.
- A browser: none of these suites loads the web console. The browser suites are described in the [real UI validation](real-ui-validation.md).
- The opt-in contract and live tests against Loki, Tempo and Alloy are skipped unless `LARI_OBS_CONTRACT=1` or `LARI_OBS_LIVE=1` is set (see the [observability tests](../observability/contract-tests.md)).

## Platform note

On Windows, run the commands inside a Linux distribution that has the Docker Engine, or in any shell whose Docker client reaches a Linux daemon, and keep the clone on that environment's own file system. Convert `helm/` and `scripts/` shell files to LF line endings if they were checked out with CRLF.
