# Developer scripts

| Script | Purpose |
| --- | --- |
| `pack-core.ps1`, `pack-framework.ps1`, `new-local-feed-config.ps1`, `package-provenance.ps1` | Local NuGet validation feed; see [local package feed](../docs/local-package-feed.md). `package-provenance.ps1` holds the shared commit and package verification helpers. |
| `prepare-web-package.mjs`, `check-web-package-wrapper.mjs` | Build and verify the root `@lari/web` npm wrapper. The root `package.json` runs them from its `prepare` and `prepack` scripts; see [frontend README](../frontend/README.md). |
| `smoke-distributed.ps1` | Distributed sample smoke flow; see [distributed samples](../docs/examples/distributed.md) and [Distributed sample smoke](#distributed-sample-smoke). |
| `run-sample-tests.sh` | Runs only the `Lari/Lari.Samples.*.Tests` projects, prints each project's duration and fails a project over 30 seconds (the CI step "Run sample smoke tests"); see [Sample smoke tests](#sample-smoke-tests). |
| `local-stack.sh` | Runs the community stack (API, web, MongoDB persistence, Qdrant and Neo4j) from a checkout with Docker Compose. `update` (default) rebuilds and restarts keeping the keys and volumes (`LARI_ENCRYPTION_KEY`, `NEO4J_PASSWORD`, `MONGO_PASSWORD`, `MONGO_APP_PASSWORD`, `MONGO_BACKUP_PASSWORD` and the MongoDB TLS certificates in the state directory); `backup`, `restore <file> [--yes] [--into-new-db NAME]` and `--mongo-backup` back up and restore MongoDB; `recreate` starts clean after a confirmation; `stop` and `status` are also available; `--persistence mongodb|postgresql|memory` chooses the store (recorded in the state file, default MongoDB; switching an existing install refuses without `--yes` and says nothing is migrated), `--no-persist` is `--persistence memory`; `--no-rag-stores` leaves Qdrant and Neo4j out (RAG then uses the in-memory vector store), `--no-web` starts the API only and `--no-build` restarts with the images that exist; `--cli-agents` / `--no-cli-agents` switch the API to the image that bundles the CLI agents, with `--cli-workspace` adding the typed workspace tools (see [CLI agents](../docs/runtime/cli-agents.md)); `backup --keep N` keeps the newest N dumps (default 10, 0 keeps all); `--observability` / `--no-observability` add or remove Loki, Prometheus, cAdvisor and Grafana (recorded in the state file as `LARI_OBSERVABILITY`, with a generated `GRAFANA_ADMIN_PASSWORD`; Grafana on `127.0.0.1:3001`; `status` prints the URL; Prometheus also scrapes the native metrics of Qdrant), `--mongo-exporter` / `--no-mongo-exporter` (with observability and MongoDB: the Percona exporter profile and the `lari_monitor` user, recorded as `LARI_MONGO_EXPORTER` and a generated `MONGO_MONITOR_PASSWORD`; refused without observability). A state file that lacks a key (written by an older version of the script) is not repaired: `update` stops with "this state file is incomplete" and tells you to run `recreate`. `COMPOSE_PROJECT_NAME`, `LARI_STATE_DIR`, the ports and image tags select a separate stack. See the [Api README](../Lari/Lari.AI.Api/README.md#rag-stores-qdrant-and-neo4j). |
| `observability/` | Standalone tools for the tests: `monitor-resources.sh` (docker stats or kubectl top to CSV), `summarize-resources.mjs` (p50/p95/max and recommended requests and limits plus a values snippet), `loki-errors.mjs` (error report grouped by template), `audit-logs.mjs` and `audit-traces.mjs` (telemetry quality audits), and `dashboards/` (the Grafana dashboards generated from jsonnet: `build.mjs`, `lint.mjs`, `check-metrics.mjs`, `fetch-tools.mjs`, the metric inventory). See [observability/README.md](observability/README.md). |
| `smoke-oss-api-container.sh`, `smoke-oss-web-container.sh`, `smoke-oss-web-compose.sh`, `smoke-oss-local-chat.sh`, `smoke-oss-rag-stores.sh`, `smoke-oss-persistence.sh` | Container smoke tests; see [container smoke tests](../docs/operations/container-smoke-tests.md) and [Container smoke tests](#container-smoke-tests). |
| `real-tests/run.mjs` | Real-world validation harness for a running host: suites for providers, tools, agents, skills, hooks, approvals, background actions, long input, pricing, budgets, usage (ledger, rollups, repricing, export), memory and memory policies, RAG and retrieval policies, platform administration and persistence, with Markdown and JSON reports; see [Real-world validation](../docs/operations/real-world-validation.md) and its [README](real-tests/README.md). `real-tests/coverage-map.mjs` prints which documented API routes the scenarios call (static analysis, no host); see the [coverage map](../docs/operations/real-test-coverage-map.md). |
| `tests/real-tests-fixtures.test.mjs`, `tests/real-tests-hooks-skills.test.mjs`, `tests/real-tests-policies.test.mjs`, `tests/real-tests-coverage.test.mjs` | Offline unit tests (`node --test`) of the harness: the base-data seed engine against a fake host (including the ranking corpus), the hook and skill helpers, the policy and ranking helpers with the ranking corpus and the load of the new suites, and the coverage map parser. They need no host and no provider. |
| `validate-l4ri-app.sh`, `validate-l4ri-infra.sh`, `smoke-l4ri-infra-cluster.sh` | Offline Helm validation and a disposable k3d smoke of the infrastructure chart; see the chart READMEs under `helm/` and [Helm validation and smoke](#helm-validation-and-smoke). |
| `verify-l4ri-cluster.sh`, `load-local-echo-runs.mjs` | The k3d cluster run of the application chart: `up`, `install`, `netpol`, `resources` and `down` on a cluster named `l4ri-*` (one server, two agents), each printing the command it runs (`--dry-run` prints without running), with the profile `helm/l4ri-app/values-examples/k3d-verification.yaml`; `load-local-echo-runs.mjs` starts concurrent `local-echo` runs (`--url`, `--clients`, `--seconds`, `--agent`) and prints runs, failures, `429` answers and the p50 and p95 latency. The Docker host needs at least 12GB; see [Helm cluster verification](../docs/operations/helm-cluster-verification.md). Tested offline by `tests/verify-l4ri-cluster.test.sh`, `tests/load-local-echo-runs.test.mjs` and `tests/k3d-verification-profile.test.mjs`. |
| `compare-budget-progress.mjs` | Reads `/api/admin/budgets/progress` from each replica (`--url` once per replica) and fails when `wouldBlockNextCall` or `estimatedNextCallTokens` differ; `--save` and `--compare` check the same values before and after a restart. Tested offline by `tests/compare-budget-progress.test.mjs`. |
| `benchmark-budget-holds.sh` | Benchmark of hold plus release on the budget hold stores (memory, MongoDB, PostgreSQL, Redis, Redis down) with one and two replicas, on its own throwaway containers. Guide: [Billing and pricing](../docs/core/billing-and-pricing.md). |
| `k3d-replicas.sh` | The two-replica k3d run of the application chart: one server and two agents, an NFS provisioner for the `ReadWriteMany` workspace volume, the replicated profile and the printed commands of fourteen checks (`up`, `nfs`, `install`, `scenarios`, `down`, `--dry-run`). Guide: [Replicated install](../docs/operations/replicated-install.md#trying-two-replicas-on-a-local-cluster). |
| `lib-mongo-smoke.sh` | Sourced by the smoke scripts: exports the MongoDB passwords and a throwaway CA and server certificate that `compose.yaml` requires (`mongo_smoke_env_setup`, `mongo_smoke_env_cleanup`). |
| `lib-status-smoke.sh` | Sourced by `smoke-oss-rag-stores.sh` and `smoke-oss-persistence.sh`: polls `GET /api/admin/system/status` and `/storage` with the first administrator until the stores are reported healthy; tested by `tests/lib-status-smoke.test.sh`. |
| `pull-test-images.sh` | Optional first step on a machine with an empty Docker image cache: pulls the ten images the Testcontainers suites use, one after the other, before the first `dotnet test`; see [Deterministic tests](#deterministic-tests). |
| `qa-integration.ps1`, `Invoke-LariTestProjects.ps1` | Integration-test runner (helper module `Invoke-LariTestProjects.ps1`, dot-sourced by the runner, not run directly). |
| `install-l4ri-infra-local.sh`, `build-l4ri-images.sh`, `resolve-commit-image-tag.sh` | Described below. |
| `generate-recording-wrappers.mjs` | Writes `CostRecordingGenerationClients.Wrappers.g.cs`, one class per combination of optional capabilities of a generation client; `--check` fails when it is stale (run in CI). |
| `check-changelog.mjs` | Checks the changelog fragments and that each `feat`, `fix`, `perf` or breaking commit brings one (see [Repository checks](#repository-checks)). |
| `check-doc-links.mjs`, `check-doc-claims.mjs`, `check-mojibake.mjs` | Documentation link check, documentation policy and identifier check, and text-encoding check; see [Repository checks](#repository-checks). |
| `update-openrouter-pricing.mjs` | Refreshes the OpenRouter file of the bundled price catalog from OpenRouter's public models API; see [Pricing catalog](#pricing-catalog). |
| `tests/update-openrouter-pricing.test.mjs` | Offline contract test of that updater (`node --test`), using a saved response in `tests/fixtures/`. |
| `tests/infra-redis-auth.test.mjs`, `tests/k3d-verification-profile.test.mjs` | Static checks without Helm (`node --test`): the `l4ri-infra` Redis template has no unauthenticated branch and reads its password from the Secret, and every key of the k3d profile exists in the chart values. |
| `tests/helm-values-keys.test.mjs` | Static check without Helm (`node --test`): every `api.config.*` key that the `l4ri-app` API ConfigMap template reads exists in `values.yaml` at the same path. |
| `audit-fields/audit-fields.mjs`, `tests/audit-fields.test.mjs` | Field audit: lists every module parameter and every text input of the web sources, flags the ones that look constrained (`audit-fields/field-patterns.json`) and checks that each is declared with a type or justified (`audit-fields/justifications/*.json`). `node scripts/audit-fields/audit-fields.mjs --out <directory>` writes the full tables as JSON and Markdown; the test runs with `npm run test:node` in `frontend/packages/web`. |
| `tests/*.test.sh` | Contract tests for the image builder, the infrastructure installer and the cluster script (all with mocked CLIs), the tag resolver (a Git fixture matrix), the `local-stack.sh` state handling (the required keys, the store choice, TLS; Docker stubbed) and the status polling of the smokes; none builds images or contacts a cluster. On Git Bash for Windows run `local-stack-state.test.sh` with `MSYS_NO_PATHCONV=1` and a `TMPDIR` in `C:/...` form so the native OpenSSL can write the certificates. |
| `ui-tests/run.mjs` | Real UI validation of a running stack: drives the web console in Chrome (Playwright) through sign-in, navigation, chat with a real provider, approvals, RAG, memory, administration, phone layout, keyboard and accessibility, with Markdown and JSON reports, screenshots and traces; see [Real UI validation](../docs/operations/real-ui-validation.md). `ui-tests/coverage-map.mjs` prints which screens a scenario exercises (static analysis, no host). Offline unit tests: `tests/ui-tests-*.test.mjs`. |
| `screenshots/` | Maintainer harness that seeds the synthetic data set and takes every image of the [screenshot gallery](../docs/frontend/screenshots.md) with Playwright; see its [README](screenshots/README.md). |
| `internal/` | Maintainer release tooling; it is not part of the public distribution and is not documented here. |

## Install generic community infrastructure in an existing cluster

`install-l4ri-infra-local.sh` installs only the community `l4ri-infra` chart. It requires an explicit
kubeconfig file and exact context name, builds chart dependencies in a temporary copy, and never
creates/deletes a cluster or changes the user's default kubeconfig/context. The `local` profile
installs the generic MongoDB, Redis, Qdrant, Kafka, Neo4j, and S3-compatible services with the
disposable settings documented in the chart README. The `empty` profile creates the Helm release
without enabling those services. Neither profile installs the API, frontend, observability stack,
or product-specific workloads.

The script needs `helm` and `kubectl` and network access to the Qdrant and Neo4j chart repositories (added to a temporary Helm configuration). It runs `helm upgrade --install l4ri-infra` with `--create-namespace --wait --timeout 15m`, so the release is always named `l4ri-infra`, and with the `local` profile it rewrites the Neo4j advertised addresses for the chosen namespace. Missing or invalid arguments exit with status 2.

Example for a dedicated development context:

```sh
bash scripts/install-l4ri-infra-local.sh \
  --kubeconfig /path/to/l4ri-dev.kubeconfig \
  --context l4ri-dev \
  --namespace l4ri-local \
  --profile local
```

Do not select the `local` profile for a shared or production cluster. The script does not remove
releases or persistent volumes; removal and data-retention decisions remain explicit operator work.
The default namespace is `l4ri-local`; `default`, `kube-system`, `kube-public`, and
`kube-node-lease` are rejected. Mocked CLI boundary coverage is available with
`bash scripts/tests/install-l4ri-infra-local.test.sh` and does not contact a cluster.

## Build the community product images

`build-l4ri-images.sh` builds the community API and web images directly from this checkout. It does not
require a NuGet feed or a Kubernetes context. The default image tag
is the community commit, with a content digest suffix for a dirty worktree; set `L4RI_IMAGE_TAG` to use an
explicit tag. The script writes image IDs, the source commit/worktree identity, and lockfile hashes to
`${XDG_CACHE_HOME:-$HOME/.cache}/l4ri/provenance/oss-<tag>.json` (override with
`L4RI_PROVENANCE_FILE`, or change only the directory with `L4RI_PROVENANCE_DIR`). The script needs `docker`, `git`, `sha256sum`, `python3`, `awk` and `cut`, and fails if a provenance file for the same tag already exists with different image IDs or lockfile hashes. Default image names `lari-api` and `lari-oss-web` match the community Compose
profile and application chart; override them with `L4RI_API_IMAGE_REPOSITORY` and
`L4RI_WEB_IMAGE_REPOSITORY` for other runtimes. The matching contract test uses a mocked Docker CLI:
`bash scripts/tests/build-l4ri-images.test.sh`.

## Resolve image tags from a Git worktree

`resolve-commit-image-tag.sh` is the shared image-tag implementation. Source it from a Bash build
script, then call `resolve_commit_image_tag <repository-root> [requested-tag]`.

- A clean worktree returns its 40-character `HEAD` SHA.
- A dirty worktree returns `<sha>-dirty-<12-character-digest>`; the digest includes staged and
  unstaged tracked changes plus untracked, non-ignored files.
- A requested tag is returned unchanged for controlled local scenarios.
- CRLF-only working-tree changes do not create a dirty suffix.

Run the isolated regression matrix with:

```bash
bash scripts/tests/resolve-commit-image-tag.test.sh
```

The helper identifies one Git tree at a time. For release images, record the source commit, package
version, image digest, and provenance together when the maintainers prepare a release.

## Integration-test runner

Run the generic community integration suites together:

```powershell
./scripts/qa-integration.ps1
```

From Bash (Linux, macOS) the script is not executable on its own; start it through PowerShell 7: `pwsh ./scripts/qa-integration.ps1` (arguments follow the script name).

By default it runs [`Lari.AI.Integration.Tests`](../Lari/Lari.AI.Integration.Tests/README.md), `Lari.AI.Persistence.Integration.Tests`, and
`Lari.AI.Storage.Integration.Tests` in sequence. Use `-ProjectPath <path.csproj>` to select a
different project, `-Configuration Release` for Release output (the default is `Debug`),
`-TestOutput Detailed` for verbose test output (default `Normal`), `-InfrastructureMode
auto|external|testcontainers` to override `LARI_TEST_INFRA_MODE` for this run, or `-NoRestore` after an
explicit restore. The script exits with the helper's exit code; it returns 127 when `dotnet` is missing and 2
for a missing or non-`.csproj` project path.

`LARI_TEST_INFRA_MODE` controls the generic graph/vector, persistence, and object-storage fixtures:

- `auto` (default) reuses an external service only when its `LARI_TEST_*` variable was explicitly
  set and the service is reachable, then attempts owned Testcontainers for the rest. No fixture
  probes default localhost endpoints: the persistence contracts include fixed PostgreSQL tables and
  Redis keyspace indexes, and a machine may host a real local cluster on the default ports.
- `external` only checks services whose variables are set and does not start containers; services
  with no variable are skipped with a reason that names the variable, and nothing connects to them.
- `testcontainers` requires a Docker-compatible runtime and requires disposable services to start.

Service addresses are inherited from the environment and have no built-in defaults: set a variable only for a disposable service you own. Core/runtime graph/vector integration tests
read `LARI_TEST_QDRANT_HOST`, `LARI_TEST_QDRANT_PORT`, `LARI_TEST_NEO4J`, and
`LARI_TEST_NEO4J_PASSWORD`; their fixture provisions only Qdrant and Neo4j. Persistence tests read
`LARI_TEST_MONGO`, `LARI_TEST_REDIS`, `LARI_TEST_POSTGRES`, and the same Neo4j/Qdrant variables.
Their fixture provisions MongoDB, Redis, PostgreSQL, Neo4j, and Qdrant, or reuses only explicitly
configured reachable endpoints in `auto` mode. It removes only its own containers. PostgreSQL
contracts drop fixed table names and Redis tests use fixed keyspace indexes, so select
`testcontainers` or disposable isolated endpoints. Storage tests read `LARI_TEST_S3_ENDPOINT`,
`LARI_TEST_S3_ACCESS_KEY`, `LARI_TEST_S3_SECRET_KEY`, `LARI_TEST_AZURE_BLOB`,
`LARI_TEST_GCS_HOST`, and `LARI_TEST_GCS_PORT`; their fixture provisions only S3Mock, Azurite, and
fake-gcs-server. Keep credentials out of diagnostics and logs.

Machine prerequisites of the suites (a Linux or macOS host with Docker Engine, the .NET SDK and Node.js 20 or later):

- **Open-file limit.** A fresh Docker Engine starts containers with a limit of 1024 open files, under which MongoDB aborts while the persistence suite runs (`FTDC` fatal assertion, container exit code 139). The persistence fixture sets `nofile` 64000 on its MongoDB container itself, so no `default-ulimits` entry in `/etc/docker/daemon.json` is needed. A suite that starts its own MongoDB some other way still needs the daemon setting.
- **Images.** The fixtures pull `mongo:8.0.32`, `redis:8.10.1`, `postgres:17.11-alpine3.23`, `qdrant/qdrant:v1.18.1`, `neo4j:5.10`, `adobe/s3mock:5.2.3`, `fsouza/fake-gcs-server:1.54.0`, the default Azurite image of `Testcontainers.Azurite`, `confluentinc/cp-kafka:7.5.12` and the Testcontainers resource reaper `testcontainers/ryuk:0.14.0`; the machine needs access to a registry for them (about 5 GB), and no live service is contacted.
- **Docker next to the tests.** Run `dotnet test` where the Docker daemon runs (see below). The persistence suite starts five containers at once, so give the daemon a few GB of memory.
- **.NET root.** The CLI workspace sample hands its fake CLI the runtime root of the running host, so an SDK from `dotnet-install.sh` under a user folder needs no registration in `/etc/dotnet`.
- **PowerShell.** `qa-integration.ps1` and `scripts/smoke-distributed.ps1` need PowerShell 7 (`pwsh`); where it is not available run the equivalent `dotnet test --project <project>` commands.

Each fixture owns and removes only the containers it creates. `testcontainers` mode is the no-skip
gate for the provisioned services; persistence also converts a mid-run loss of a required service
into a failure. Run .NET in the same OS/runtime environment that exposes the Docker daemon.

### Deterministic tests

`dotnet test --solution Lari.slnx` runs many test assemblies at the same time, so on a small or busy machine every test that depends on wall-clock time can miss its window. The suites follow these rules, and new tests should too:

- **No assertion on wall time, no sleep as synchronization.** A test waits for the event it needs (a `TaskCompletionSource`, a polled store value) with a generous bound (60 to 120 s; the xUnit `Timeout` of a test is 120 s) that only fails on a defect. A short window is used only to prove that something stays quiet.
- **Time that a feature measures is injected.** Tests that exercise run timeouts or sweeps use a manual or stepped `TimeProvider` (`ManualTimeProvider` in the sample test helpers), and advance it after the awaited event, so a loaded machine cannot expire a healthy run.
- **A limit that belongs to one leg applies to that leg.** A tight limit for a resumed run is given to the resumed run only; the first leg, which must reach the approval pause, runs under the default limit.
- **Process-wide state is not shared with parallel tests.** Classes that change the `HTTP_PROXY` variable (read by every default `HttpClient`), `Console.Error` or the static Serilog logger run in a collection with parallelization disabled (`ProcessWideState` in `Lari.AI.Runtime.Tests`, `ObservabilityProcessWideStateCollection` in `Lari.AI.Api.Tests`). Tests that use a loopback server build their client with `new SocketsHttpHandler { UseProxy = false }`.
- **Operating-system ports are not assumed to stay free.** A check that a listener is gone retries while another test's listener holds the port, and a check that a bridge no longer answers accepts a refused connection or an answer that is not the bridge's.
- **A freshly written executable can be briefly busy.** The kernel refuses to `exec` a file that any process still holds open for writing (`ETXTBSY`, "text file busy"), and a child that another thread forked at that moment inherits the write handle until its own `exec`. `CliProcessSupervisor` and `StdioMcpClient` start their processes through `ProcessStart`, which retries only that error for a short time.
- **Diagnostics are read before the process that wrote them is disposed.** `StdioMcpClient` waits briefly for the error stream of an MCP server that exited on start-up before it fails the pending request.
- **A test clock is advanced until the awaited thing has happened.** A single `Advance` after a fixed real-time wait reaches only the timers that exist at that moment; harnesses that wait for an asynchronous shutdown (the Loki sink tests) advance again on every pass until it has finished.
- **Accounting that two threads share is counted once**, so a slow loop cannot count an event that `Dispose` already counted.
- **A fake server answers what it was asked.** A fake MCP server that writes an over-long line waits for the `tools/call` request first, so the client is never found already failing in the middle of its handshake.
- **UI tests wait for what they read.** The jsdom suites of `frontend/packages/web` `await` the element they assert on (`findBy`, `waitFor`), and `tests/ui/setup.ts` raises the default timeout of those queries to 15 s. Role queries (`getByRole` with a name) are slow in jsdom on screens with many antd styles, so heavy panels use text lookups and a longer per-test timeout.

Two settings keep long runs stable:

- **xUnit host shutdown.** `Lari/xunit.runner.json` sets `shutdownForegroundThreadWaitSeconds` to 120 and `Lari/Directory.Build.targets` copies it next to every test host, so a host with a lingering foreground thread is not ended before the tests report.
- **Time limits are wall-clock time.** A stalled machine expires an xUnit `Timeout` while nothing runs, so the limits of the sample test projects are 120 s.

**Cold image cache.** The first solution run on a machine with an empty Docker image cache downloads about 5 GB of images while the test hosts already run, which can push timing-sensitive tests over their limits. Run `bash scripts/pull-test-images.sh` once before the first `dotnet test --solution Lari.slnx`: it pulls the ten images one after the other, skips those already present (`--list` prints them), downloads nothing else and starts no container. If a first run still fails on a cold machine, run it again once after the pull.

## Distributed sample smoke

`smoke-distributed.ps1` builds and launches the sample control plane, the retrieval and memory workers and a shared Qdrant store, then drives the console client through the runtime overview, RAG ingest/search and memory ranking. Local gRPC uses h2c, so use it only in a trusted development environment.

| Parameter | Default | Effect |
| --- | --- | --- |
| `-NoLaunch` | off | Use hosts that are already running at `-ControlPlaneUrl` and the sample gRPC ports. |
| `-NoBuild` | off | Skip the build when the solution is already built. |
| `-ControlPlaneUrl` | `http://localhost:15080` | HTTP URL of the control-plane REST endpoints. |
| `-QdrantUrl` | none | Existing Qdrant gRPC URL. When omitted, the script starts and later removes a temporary Qdrant container, which needs `docker`. |

## Container smoke tests

The container smoke scripts (`smoke-oss-*.sh`) need `docker`, `curl`, `openssl` and `python3` on the `PATH` (install them with your package manager; none of the scripts needs `jq` or `unzip`), pick free local ports, bind them to `127.0.0.1` and remove their containers and images on exit. They refuse to reuse an existing container or Compose project. Run them from a Bash shell (Linux or macOS).

| Script | What it checks |
| --- | --- |
| `smoke-oss-api-container.sh` | Builds the API through [`compose.yaml`](../Lari/Lari.AI.Api/compose.yaml), waits up to 180 s for `/health/ready` (the API waits for the healthy MongoDB, Qdrant and Neo4j), requests `/api/lari/status` and fails if the image contains an assembly outside the community distribution (a file-name check). Needs `docker compose`. |
| `mongo-tls.sh` | Generates (or renews, 30 days before expiry) the local CA and the MongoDB server certificate of the Compose install (SANs `mongo`, `localhost`, `127.0.0.1`; server certificate two years, CA five); idempotent, prints `generated`, `renewed` or `unchanged`. Used by `local-stack.sh` and the smoke scripts. |
| `backup-mongo.sh`, `restore-mongo.sh` | `mongodump --archive --gzip` of the application database over TLS as `lari_backup` from a throwaway container on the stack's network, into a mode-600 timestamped host file (`--keep N`, `--list`); restore replaces the data with `--yes` or restores beside it with `--into-new-db NAME`. Also `local-stack.sh backup` and `restore`; see the [runbook](../docs/operations/mongodb-backup-restore.md). |
| `smoke-oss-persistence.sh` | Starts the API and MongoDB (RAG stores left out with `compose.no-rag-stores.yaml`), asserts that MongoDB refuses a connection without TLS, that the API connects as `lari_app` and never as root, that `lari_app` cannot drop or write another database, create users, read `admin` or see other databases, and that `mongo-init` is idempotent; creates an administrator, a module parameter, a secret, an agent and a chat session, restarts the API and then MongoDB and checks all of it, the earlier token and the `mongodb` Persistence module are still there; the System status must then report MongoDB and Redis healthy (`scripts/lib-status-smoke.sh` polls `GET /api/admin/system/status` for up to 60 seconds); then checks that `compose.no-persistence.yaml` loses the state. |
| `smoke-oss-rag-stores.sh` | Starts the API, MongoDB, Qdrant and Neo4j of the same Compose file, checks the three stores are healthy, internal-only (no published port, all capabilities dropped), that the API lists the default modules (`qdrant`, `neo4j`, the providers and the core modules) as enabled and does not echo the Neo4j password,, that the System status reports MongoDB, Redis, Qdrant and Neo4j healthy and the storage view measures Qdrant and Neo4j (60-second polls of `/api/admin/system/status` and `/storage` with the first administrator), and that creating and deleting a RAG collection creates and removes a Qdrant collection. Needs a provider-free `docker compose`; document ingestion is not covered (it needs an embedding provider). |
| `smoke-oss-web-container.sh` | Builds `frontend/apps/oss-web/Dockerfile`, runs it unprivileged (read-only root filesystem, tmpfs `/tmp`, all capabilities dropped, port 8080) and checks user 101, no effective capabilities, `/`, `/config.js`, the `/admin/storage` deep link, that `config.js` precedes the bundle, the `LARI_API_URL` default and override, the `LARI_RUNTIME_CONFIG_MODE=configMap` mode, and rejection of `javascript:` and empty-authority URLs. |
| `smoke-oss-web-compose.sh` | Starts the API and the `web` profile of the same Compose file under a temporary project, waits up to 90 s for the API and 60 s for the frontend, and checks the runtime API URL, root, deep link and `/api/lari/status`, and that the frontend is healthy on container port 8080 with a read-only root filesystem and all capabilities dropped. |
| `smoke-oss-local-chat.sh` | Starts the API of the same Compose file with `DefaultAgent__ChatClientName=local-echo` and `DefaultAgent__ModelId=local-echo-1`, creates the administrator, checks that the default modules (local-echo, the providers, Qdrant, Neo4j) are enabled for the tenant, sends one chat message and checks the streamed reply (`Local echo: ...` in at least two deltas), then asks for one tool call (`tool:generate_guid`). No key, no outbound network after the image build. |

## Helm validation and smoke

- `validate-l4ri-app.sh` needs only `helm`. It writes synthetic values to a temporary directory, runs `helm lint` and `helm template` for the standalone, consumer-extension and API-only cases, and asserts that invalid inputs (ingress without hosts, reserved `extraEnv` names, added web capabilities, inline credentials with an existing Secret, `redis.required` without a connection string, Neo4j and OpenTelemetry without their Secret values, and invalid observability or scrape values) fail rendering. It also checks the web hardening settings, the probe and scrape-port rendering and which values roll the pod-template annotations. It does not use the network or a cluster.
- `validate-l4ri-infra.sh` needs `helm` and network access: it adds the Qdrant and Neo4j repositories to a temporary Helm configuration, builds the chart dependencies, then lints and renders the default, local, existing-Secret and external-provider cases, and asserts that every Redis render starts with `--requirepass` from a Secret (generated, fixed or existing). Generated dependency archives are removed afterwards when none existed before.
- `smoke-l4ri-infra-cluster.sh [--with-upstream-charts] [--soak SECONDS] [cluster-name]` needs `docker`, `helm`, `k3d`, `kubectl` and `timeout` plus network access for images and for the two Helm chart archives (Qdrant and Neo4j, which `helm` needs to render the release even when they stay disabled). The cluster name defaults to `l4ri-infra-smoke`, must not already exist, and is deleted on exit together with the release and the temporary kubeconfig and Helm directories under `/tmp/l4ri-infra-*`. The k3d cluster runs without the Traefik and ServiceLB add-ons. The default run installs `values-local.yaml` with MongoDB, Redis, Kafka and object storage and asserts, each check under a hard timeout (`L4RI_SMOKE_CHECK_TIMEOUT`, default 120 s): every StatefulSet reports `readyReplicas=1`; the Services keep the documented NodePorts; MongoDB answers `ping` with `ok: 1`; Redis requires its generated password (a client without it gets `NOAUTH`; with the password read from the Secret `l4ri-redis-auth` it answers `PONG` and accepts `SET`/`GET`); Kafka is a single combined KRaft controller and broker (a leader and one voter), the topics `lari.run.events` (3 partitions) and `lari.system.audit` (1 partition) exist, and a message produced to `lari.run.events` is consumed back; the buckets `lari-objects` and `lari-artifacts` were created; no container restarted. `--with-upstream-charts` also enables Qdrant (`GET /readyz` answers 200) and Neo4j (`cypher-shell` over Bolt returns `1`) and downloads their charts and images. `--soak SECONDS` waits before the final restart check. The script prints the image digests it pulled and `kubectl top pods`.

## Sample smoke tests

`run-sample-tests.sh` runs every `Lari/Lari.Samples.*.Tests` project one at a time with `dotnet test --project`, prints a summary line per project with its wall-clock seconds, and exits non-zero when a project fails or takes longer than the budget. It is a separate CI step so a sample failure, or a sample that outgrew its 30-second smoke budget, is visible on its own; the same tests also run in the solution-wide test step. Run it from the repository root after building the solution.

| Variable | Default | Effect |
| --- | --- | --- |
| `LARI_SAMPLE_TEST_CONFIGURATION` | `Release` | Build configuration to test; use `Debug` after a plain `dotnet build Lari.slnx`. |
| `LARI_SAMPLE_TEST_BUDGET_SECONDS` | `30` | Per-project budget, including test host start-up. |
| `LARI_SAMPLE_TEST_NO_BUILD` | `1` | Use the existing build; set `0` to let `dotnet test` build first. |

## Pricing catalog

`Lari/Lari.AI.Core/Billing/Catalog/Data/` holds the bundled catalog of public list prices, one JSON file per provider (see [Billing and pricing](../docs/core/billing-and-pricing.md#bundled-price-catalog)).

```sh
node scripts/update-openrouter-pricing.mjs                  # fetch https://openrouter.ai/api/v1/models?output_modalities=all, no key needed
node scripts/update-openrouter-pricing.mjs --as-of YYYY-MM-DD
node scripts/update-openrouter-pricing.mjs --check          # no write; exit 1 when entries would change
node scripts/update-openrouter-pricing.mjs --input saved.json --output out.json   # offline, deterministic
```

The output is a pure function of the API response and the `asOf` date: entries are sorted by id (ordinal), keys have a fixed order, there is no run timestamp, and the only value that changes between two runs on the same response is `asOf` (default: today, UTC). An empty response never overwrites the file. A verified entry in the existing output file whose `sourceUrl` is not the API docs URL (a per-unit price confirmed by hand on the OpenRouter model page) is kept when the API still lists no usable price for that model, so a refresh does not turn it back into an unverified entry. The script header documents the field mapping (OpenRouter quotes USD per token, the catalog stores USD per 1M tokens). The other provider files have no machine-readable public source; they are maintained by hand from the official pages listed in [token pricing sources](../docs/providers/token-pricing.md#maintaining-the-catalog). After either kind of update run the `Lari.AI.Core.Tests` project, which validates every file.

## Repository checks

- `node scripts/check-changelog.mjs [--from <ref>] [--to <ref>]` refuses a malformed file in `changelog/unreleased/` and a `feat`, `fix`, `perf` or breaking commit without a new or changed fragment (a breaking one needs `type: breaking`), unless the commit message has the line `Changelog: skip`. Without `--from` it checks what the branch adds to `develop`, `origin/develop` and `origin/main`. It reads local git only and needs the full history; CI passes the base of the pull request or push. Exit 1 for a problem, 2 for a usage or git error. The format is described in [CONTRIBUTING.md](../CONTRIBUTING.md#changelog-fragments).
- `node scripts/check-doc-links.mjs` validates relative Markdown links and heading anchors in all `.md` files outside `node_modules`, `bin`, `obj`, `dist`, `src` and a few tool folders. It exits 1 and lists each broken link.
- `node scripts/check-doc-claims.mjs [--identifiers]` checks the public Markdown against the repository policy: no link into maintainer-only folders that are not part of the public distribution, and no AI-tool authoring traces such as attribution trailers. It exits 1 on a violation. With `--identifiers` it also extracts the backticked source paths, `Section:Key` configuration keys, environment variables, command-line flags, HTTP routes and type names from the documentation and lists each one it cannot find in the source tree. That list is advisory (exit code 0), because intentional examples, third-party names and placeholders also appear in it; review every entry after a larger change.
- `node scripts/check-mojibake.mjs [--fix] [root ...]` fails when `.ts`, `.tsx`, `.css`, `.cs`, `.md`, `.json` or `.html` files under `frontend` and `Lari` (or the given roots) contain UTF-8 text that was re-saved as Windows-1252. `--fix` rewrites the files. CI runs it without `--fix`.
- `prepare-web-package.mjs` and `check-web-package-wrapper.mjs` are not run by hand: `npm pack --dry-run` at the repository root triggers them through `prepare` and `prepack`.
